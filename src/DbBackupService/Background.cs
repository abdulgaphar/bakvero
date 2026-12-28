using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Cronos;

namespace DbBackup;

public class Scheduler(Store store, JobRunner runner, ILogger<Scheduler> logger) : BackgroundService
{
    public static DateTime? Next(string cron, DateTime fromUtc) => CronExpression.Parse(cron).GetNextOccurrence(fromUtc, TimeZoneInfo.Local);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        bool first = true;
        do
        {
            try
            {
                var now = DateTime.UtcNow;
                var last = store.GetTime("schedule:last") ?? now;
                if (last > now) last = now;
                bool afterStop = first && now - last > TimeSpan.FromMinutes(2);
                foreach (var job in store.All<Job>().Where(j => j.Enabled && (!afterStop || j.RunMissed)))
                {
                    var due = job.Schedules.Where(s => Next(s.Cron, last) <= now).ToList();
                    if (due.Count > 0) runner.StartBackup(job, due.Max(s => s.Type), afterStop ? "missed schedule" : "schedule");
                }
                store.SetTime("schedule:last", now);
                first = false;
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "The scheduler hit an error and will try again"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

/// <summary>Watches database servers, reports service downtime and keeps history tidy.</summary>
public class Monitor(Store store, ILogger<Monitor> logger) : BackgroundService
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly Dictionary<string, int> _failures = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("DBBACKUP_MONITOR_SECONDS"), out var s) ? s : 60));
        await Guard("start check", async () =>
        {
            var alive = store.GetTime("service:alive"); bool alerted = store.GetState("watchdog:down") != null;
            store.SetState("watchdog:down", null);
            if (alive is { } t && (alerted || DateTime.UtcNow - t > TimeSpan.FromMinutes(10)))
                await Alert(new(NoticeKind.Up, "Backup service is running again", $"Server: {Environment.MachineName}\nThe service was not running from {t.ToLocalTime():yyyy-MM-dd HH:mm} to {DateTime.Now:yyyy-MM-dd HH:mm}. Jobs set to run after downtime start now."), ct);
        });
        do
        {
            await Guard("heartbeat", async () =>
            {
                store.SetTime("service:alive", DateTime.UtcNow);
                if (store.Settings.HeartbeatUrl is { Length: > 0 } url) (await Http.GetAsync(url, ct)).EnsureSuccessStatusCode();
            });
            await Task.WhenAll(store.All<Connection>().Where(c => c.Monitor && c.Kind != "files").Select(c => Guard(c.Name, () => Check(c, ct))));
            await Guard("cleanup", () => { if (store.Settings.HistoryDays > 0) store.PruneRuns(DateTime.UtcNow.AddDays(-store.Settings.HistoryDays)); return Task.CompletedTask; });
        } while (await timer.WaitForNextTickAsync(ct));

        async Task Guard(string what, Func<Task> action)
        { try { await action(); } catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogWarning("{What}: {Message}", what, e.Message); } }
    }

    async Task Check(Connection c, CancellationToken ct)
    {
        string? error = null; var key = "down:" + c.Id;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try { await Engines.For(c.Kind).Test(c, limit.Token); }
        catch (Exception e) when (!ct.IsCancellationRequested) { error = e.Message; }
        bool wasDown = store.GetState(key) != null;
        if (error is null)
        {
            lock (_failures) _failures[c.Id] = 0;
            if (!wasDown) return;
            var since = store.GetTime(key)!.Value; store.SetState(key, null);
            await Alert(new(NoticeKind.Up, $"Database server is back: {c.Name}", $"It was unreachable since {since.ToLocalTime():yyyy-MM-dd HH:mm}."), ct);
            return;
        }
        int count; lock (_failures) count = _failures[c.Id] = _failures.GetValueOrDefault(c.Id) + 1;
        if (count < 2 || wasDown) return; // One failed check can be a brief network problem.
        store.SetTime(key, DateTime.UtcNow);
        await Alert(new(NoticeKind.Down, $"Database server is down: {c.Name}", error), ct);
    }

    Task Alert(Notice n, CancellationToken ct) => AlertAll(store, n, m => logger.LogWarning("{Message}", m), ct);
    public static async Task AlertAll(Store store, Notice n, Action<string> log, CancellationToken ct)
    { foreach (var e in await Notifications.SendAll(store.All<Notifier>(), n, ct)) log(e); }

    /// <summary>
    /// A stopped service cannot report itself, so Task Scheduler runs this separately every five minutes.
    /// </summary>
    public static async Task<int> Watchdog(Store store, string url)
    {
        try { (await Http.GetAsync(url + "/healthz")).EnsureSuccessStatusCode(); return 0; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            if (store.GetState("watchdog:down") != null) return 1;
            store.SetTime("watchdog:down", DateTime.UtcNow);
            await AlertAll(store, new(NoticeKind.Down, "Backup service is not running", $"Server: {Environment.MachineName}\nNo backups run until the service is started again."), Console.Error.WriteLine, default);
            return 1;
        }
    }
}

public record UpdateManifest(string Version, string Url, string Sha256, string Signature);

/// <summary>
/// Installs updates that you publish. The manifest must be signed with your ECDSA key, so a hacked web server cannot push code.
/// </summary>
public class Updater(Store store, ILogger<Updater> logger) : BackgroundService
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    public static Version Current => typeof(Updater).Assembly.GetName().Version!;
    public static byte[] SignedText(UpdateManifest m) => Encoding.UTF8.GetBytes($"{m.Version}\n{m.Url}\n{m.Sha256.ToLowerInvariant()}");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
        while (await timer.WaitForNextTickAsync(ct))
            try { if (store.Settings is { AutoUpdate: true, UpdateManifestUrl.Length: > 0 } && await Check(ct) is { } m) await Install(m, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogWarning("Update check failed: {Message}", e.Message); }
    }

    /// <summary>Returns the manifest when it is newer than this version and correctly signed.</summary>
    public async Task<UpdateManifest?> Check(CancellationToken ct)
    {
        var s = store.Settings;
        if (s.UpdateManifestUrl == "" || s.UpdatePublicKeyPem == "") throw new UserError("Set the update address and the public key first.");
        var m = await Http.GetFromJsonAsync<UpdateManifest>(s.UpdateManifestUrl, Json.Options, ct) ?? throw new UserError("The update manifest is empty.");
        using var key = ECDsa.Create();
        key.ImportFromPem(s.UpdatePublicKeyPem);
        if (!key.VerifyData(SignedText(m), Convert.FromBase64String(m.Signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) throw new UserError("The update manifest has a wrong signature, so it was refused.");
        if (!Regex.IsMatch(m.Version, @"^\d+\.\d+\.\d+$")) throw new UserError("The update manifest has an invalid version number.");
        return Version.Parse(m.Version + ".0") > Current ? m : null;
    }

    public async Task Install(UpdateManifest m, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new UserError("Updates install only on Windows.");
        if (store.Runs(null, 1, nameof(RunStatus.Running)).Count > 0) throw new UserError("A backup or restore is running. Try the update again when it has finished.");
        var folder = Path.Combine(store.DataDir, "update");
        Directory.CreateDirectory(folder);
        var setup = Path.Combine(folder, "setup.exe");
        await using (var f = File.Create(setup)) await (await Http.GetStreamAsync(m.Url, ct)).CopyToAsync(f, ct);
        if (await FileCrypto.Sha256(setup, ct) != m.Sha256.ToLowerInvariant()) { File.Delete(setup); throw new UserError("The downloaded update does not match its checksum."); }
        logger.LogInformation("Installing version {Version}", m.Version);
        // The setup program stops this service, replaces the files and starts it again.
        Process.Start(new ProcessStartInfo(setup, "/S") { UseShellExecute = false });
    }
}
