using System.Collections.Concurrent;
using System.IO.Compression;

namespace DbBackup;

/// <summary>Runs backups and restores in the background and records what happened.</summary>
public class JobRunner(Store store, ILogger<JobRunner> logger) : IHostedService
{
    readonly ConcurrentDictionary<string, string> _busyJobs = new();
    readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, Task Task)> _active = new();
    readonly SemaphoreSlim _slots = new(3, 3);
    readonly CancellationTokenSource _stopping = new();

    string WorkRoot => store.Settings.TempFolder is { Length: > 0 } t ? Path.Combine(t, "DbBackupServiceWork") : Path.Combine(store.DataDir, "work");

    public async Task StartAsync(CancellationToken ct)
    {
        foreach (var run in store.Runs(null, 1000, nameof(RunStatus.Running)))
        {
            run.Status = RunStatus.Failed; run.EndedUtc = DateTime.UtcNow; run.Error = "The backup service stopped while this was running.";
            store.SaveRun(run);
            if (store.Find<Job>(run.JobId) is { } job) _ = Task.Run(() => Tell(job, run), CancellationToken.None);
        }
        try { if (Directory.Exists(WorkRoot)) Directory.Delete(WorkRoot, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { logger.LogWarning("Could not clear the work folder: {Message}", e.Message); }
        await Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _stopping.Cancel();
        try { await Task.WhenAll(_active.Values.Select(a => a.Task)).WaitAsync(TimeSpan.FromSeconds(20), ct); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
    }

    public bool Cancel(string runId) { if (!_active.TryGetValue(runId, out var a)) return false; a.Cts.Cancel(); return true; }

    public string StartBackup(Job job, BackupType type, string trigger)
    {
        var run = new Run { Id = Store.NewId(), JobId = job.Id, JobName = job.Name, Trigger = trigger, Type = type, StartedUtc = DateTime.UtcNow };
        if (!_busyJobs.TryAdd(job.Id, run.Id))
        {
            if (trigger == "manual") throw new UserError("This job is already running.");
            run.Status = RunStatus.Skipped; run.EndedUtc = run.StartedUtc; run.Error = "The previous run of this job had not finished.";
            store.SaveRun(run);
            return run.Id;
        }
        Launch(run, async (r, log, ct) =>
        {
            try { await Backup(job, r, log, ct); }
            finally { _busyJobs.TryRemove(job.Id, out _); }
        }, job);
        return run.Id;
    }

    public async Task<string> StartRestore(BackupRecord target, RestoreRequest request, CancellationToken ct)
    {
        var connection = store.Get<Connection>(string.IsNullOrEmpty(request.ConnectionId) ? target.ConnectionId : request.ConnectionId);
        if (connection.Kind != target.Engine) throw new UserError("Choose a connection of the same database type as the backup.");
        var db = target.Meta.GetValueOrDefault("method") == "physical" ? PostgresEngine.Cluster
            : string.IsNullOrWhiteSpace(request.TargetDatabase) ? target.Database : request.TargetDatabase.Trim();
        var plan = Engines.Plan(target, store.Chain(target.ChainId));
        if (request.StopAt != null && target.Type is not (BackupType.Log or BackupType.Incremental)) throw new UserError("A stop time only works with a log backup or a MySQL incremental backup.");
        if (request.StopAt != null && target.Engine == "postgresql") throw new UserError("A stop time is not supported for PostgreSQL backups.");
        var engine = Engines.For(target.Engine);
        await engine.CheckTarget(connection, db, request, ct);
        var run = new Run { Id = Store.NewId(), JobId = target.JobId, JobName = target.JobName, Action = "restore", Trigger = "manual", Type = target.Type, StartedUtc = DateTime.UtcNow };
        Launch(run, async (r, log, token) =>
        {
            var work = CreateWork(r.Id);
            log($"Restoring {target.Database} as {(request.TargetPath is { Length: > 0 } ? request.TargetPath : db)} on {connection.Name}, using {plan.Count} backup file(s).");
            log($"Approved with {request.ApprovedBy}.");
            // Everything is downloaded, checked and unpacked before the target is changed.
            var pieces = new List<RestorePiece>();
            foreach (var b in plan) pieces.Add(new(b, await Fetch(b, work, log, token)));
            bool touched = false;
            try
            {
                touched = true;
                await engine.Restore(new() { Connection = connection, SourceDatabase = target.Database, TargetDatabase = db, Pieces = pieces, Request = request, WorkDir = work, Log = log, Ct = token });
            }
            // The restored database no longer continues the old backup chain, so the next backup must be full.
            finally { if (touched) store.SetTime(ForkKey(connection.Id, db), DateTime.UtcNow); }
            r.Status = RunStatus.Success;
            log("Restore finished.");
        }, store.Find<Job>(target.JobId));
        return run.Id;
    }

    static string ForkKey(string connectionId, string db) => $"fork:{connectionId}:{db}";

    void Launch(Run run, Func<Run, Action<string>, CancellationToken, Task> body, Job? job)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        run.Status = RunStatus.Running;
        store.SaveRun(run);
        var gate = new object();
        void Log(string line)
        {
            lock (gate) { run.Log += $"{DateTime.Now:HH:mm:ss} {line}\n"; store.SaveRun(run); }
            logger.LogInformation("{Job}: {Line}", run.JobName, line);
        }
        var started = new TaskCompletionSource();
        var task = Task.Run(async () =>
        {
            await started.Task;
            bool slot = false;
            try
            {
                await _slots.WaitAsync(cts.Token); slot = true;
                await body(run, Log, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            { run.Status = RunStatus.Failed; run.Error = _stopping.IsCancellationRequested ? "The backup service was stopped." : "Cancelled."; }
            catch (Exception e)
            {
                run.Status = RunStatus.Failed; run.Error = Describe(e);
                if (e is not UserError) logger.LogError(e, "{Job} failed", run.JobName);
            }
            finally
            {
                if (slot) _slots.Release();
                try { if (Directory.Exists(Path.Combine(WorkRoot, run.Id))) Directory.Delete(Path.Combine(WorkRoot, run.Id), true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { logger.LogWarning("Could not clear the work folder: {Message}", e.Message); }
            }
            run.EndedUtc = DateTime.UtcNow;
            if (run.Error != "") Log(run.Error); else store.SaveRun(run);
            if (job != null)
                foreach (var error in await Tell(job, run)) Log(error);
            _active.TryRemove(run.Id, out _);
        });
        _active[run.Id] = (cts, task);
        started.SetResult();
    }

    static string Describe(Exception e)
    {
        var messages = new List<string>();
        for (Exception? x = e; x != null && messages.Count < 3; x = x.InnerException) if (!messages.Any(m => m.Contains(x.Message))) messages.Add(x.Message);
        return string.Join(" ", messages);
    }

    async Task<List<string>> Tell(Job job, Run run)
    {
        var notifiers = job.NotifierIds.Select(store.Find<Notifier>).OfType<Notifier>();
        bool good = run.Status == RunStatus.Success;
        var word = run.Status == RunStatus.Partial ? "finished with problems" : good ? "succeeded" : "failed";
        var body = $"Server: {Environment.MachineName}\nStarted: {run.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\nDuration: {(run.EndedUtc ?? DateTime.UtcNow) - run.StartedUtc:hh\\:mm\\:ss}\n"
            + (run.Error == "" ? "" : run.Error + "\n") + "\n" + run.Log;
        return await Notifications.SendAll(notifiers, new(good ? NoticeKind.Success : NoticeKind.Failure, $"{char.ToUpper(run.Action[0])}{run.Action[1..]} {word}: {run.JobName}", body,
            new { run.Id, run.JobId, run.JobName, run.Action, run.Type, run.Status, run.StartedUtc, run.EndedUtc, run.Error }), CancellationToken.None);
    }

    string CreateWork(string runId)
    {
        var path = Path.Combine(WorkRoot, runId);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    async Task Backup(Job job, Run run, Action<string> log, CancellationToken ct)
    {
        var connection = store.Get<Connection>(job.ConnectionId);
        var engine = Engines.For(connection.Kind);
        var destinations = job.Destinations.Select(d => store.Get<Destination>(d.DestinationId)).ToList();
        if (destinations.Count == 0) throw new UserError("This job has no destination.");
        List<string> databases = connection.Kind == "files" ? ["files"]
            : connection.Kind == "postgresql" && connection.Get("method") == "physical" ? [PostgresEngine.Cluster]
            : job.Databases.Contains("*") ? await engine.ListDatabases(connection, ct) : job.Databases;
        if (databases.Count == 0) throw new UserError("There are no databases to back up.");

        var problems = new List<string>(); int done = 0;
        foreach (var db in databases)
        {
            var work = CreateWork(Path.Combine(run.Id, Store.NewId()));
            try
            {
                problems.AddRange(await BackupOne(job, connection, engine, destinations, db, run, work, log, ct));
                done++;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (e is not UserError) logger.LogError(e, "{Job}: {Database} failed", job.Name, db);
                problems.Add($"{db}: {Describe(e)}");
                log($"{db} failed: {Describe(e)}");
            }
            finally { try { Directory.Delete(work, true); } catch (IOException) { /* Cleared again when the run ends. */ } }
        }
        run.Status = problems.Count == 0 ? RunStatus.Success : done == 0 ? RunStatus.Failed : RunStatus.Partial;
        run.Error = string.Join("\n", problems);
    }

    async Task<List<string>> BackupOne(Job job, Connection connection, IEngine engine, List<Destination> destinations, string db, Run run, string work, Action<string> log, CancellationToken ct)
    {
        var problems = new List<string>();
        var id = Store.NewId();
        var chain = UsableChain(job, connection, db);
        log($"{db}: starting {run.Type.ToString().ToLowerInvariant()} backup.");
        var raw = Directory.CreateDirectory(Path.Combine(work, "raw")).FullName;
        var created = DateTime.UtcNow;
        var result = await engine.Backup(new()
        { Job = job, Connection = connection, Database = db, Requested = run.Type, Chain = chain, WorkDir = raw, DataDir = store.DataDir, BackupId = id, Log = m => log($"{db}: {m}"), Ct = ct });
        foreach (var w in result.Warnings ?? []) log($"{db}: {w}");
        if (result.Warnings is { Count: > 0 } ws) problems.Add($"{db}: {ws.Count} item(s) were skipped. See the log.");

        var typeName = result.Type.ToString().ToLowerInvariant();
        var name = $"{Tool.SafeName(job.Name)}_{Tool.SafeName(db.Trim('(', ')'))}_{typeName}_{created.ToLocalTime():yyyyMMdd_HHmmss}_{id[..6]}.zip";
        var file = result.IsZip ? result.Payload : Path.Combine(work, name);
        if (!result.IsZip) await Pack(result.Payload, file, ct);
        if (job.EncryptionPassword != "")
        {
            var plain = file;
            file = Path.Combine(work, name += ".aes");
            await FileCrypto.Encrypt(plain, file, job.EncryptionPassword, ct);
            File.Delete(plain);
        }
        var record = new BackupRecord
        {
            Id = id, RunId = run.Id, JobId = job.Id, JobName = job.Name, ConnectionId = connection.Id, Engine = connection.Kind, Database = db, Type = result.Type,
            ChainId = result.Type == BackupType.Full ? id : chain[0].Id, CreatedUtc = created, FileName = name, Size = new FileInfo(file).Length,
            Sha256 = await FileCrypto.Sha256(file, ct), Encrypted = job.EncryptionPassword != "", EncryptionPassword = job.EncryptionPassword, Meta = result.Meta,
        };
        await Task.WhenAll(destinations.Select(async d =>
        {
            for (int attempt = 1; ; attempt++)
                try
                {
                    using var s = Storage.Open(d, Persist);
                    await s.Upload(file, name, ct);
                    lock (record) record.CopyDestinationIds.Add(d.Id);
                    log($"{db}: stored {name} ({record.Size:N0} bytes) in {d.Name}.");
                    return;
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    if (attempt < 3 && e is not UserError) { log($"{db}: upload to {d.Name} failed, trying again: {e.Message}"); await Task.Delay(TimeSpan.FromSeconds(attempt * 5), ct); continue; }
                    lock (problems) problems.Add($"{db}: upload to {d.Name} failed: {Describe(e)}");
                    return;
                }
        }));
        ct.ThrowIfCancellationRequested();
        if (record.CopyDestinationIds.Count == 0) throw new UserError("The backup could not be stored in any destination. " + string.Join(" ", problems));
        store.AddBackup(record);

        if (job.LogShipping != null && connection.Kind == "sqlserver")
            try { await Ship(job, db, record, result.Payload, Path.Combine(work, "ship"), log, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { problems.Add($"{db}: log shipping failed: {Describe(e)}"); }
        foreach (var target in job.Destinations) await Expire(job, target, db, log, problems, ct);
        return problems;
    }

    /// <summary>The newest chain, if new backups can still build on it. Otherwise empty.</summary>
    List<BackupRecord> UsableChain(Job job, Connection connection, string db)
    {
        var full = store.Backups(job.Id, db).FirstOrDefault(b => b.Type == BackupType.Full && b.ConnectionId == connection.Id);
        if (full is null || store.GetTime(ForkKey(connection.Id, db)) is { } fork && full.CreatedUtc <= fork) return [];
        var chain = store.Chain(full.Id);
        try { Engines.Plan(chain[^1], chain); return chain; }
        catch (UserError) { return []; }
    }

    static async Task Pack(string source, string zipPath, CancellationToken ct)
    {
        await using var stream = File.Create(zipPath);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        if (File.Exists(source)) { await Add(source, Path.GetFileName(source)); return; }
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            zip.CreateEntry(Path.GetRelativePath(source, dir).Replace('\\', '/') + "/"); // PostgreSQL needs its empty folders.
        foreach (var f in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)) await Add(f, Path.GetRelativePath(source, f).Replace('\\', '/'));

        async Task Add(string path, string name)
        { await using var e = zip.CreateEntry(name, CompressionLevel.Optimal).Open(); await Tool.CopyInto(path, e, ct); }
    }

    /// <summary>Downloads a backup from the first destination that has a good copy, checks it and unpacks it.</summary>
    async Task<string> Fetch(BackupRecord b, string work, Action<string> log, CancellationToken ct)
    {
        var file = Path.Combine(work, b.Id + ".download"); var errors = new List<string>();
        foreach (var destinationId in b.CopyDestinationIds)
        {
            if (store.Find<Destination>(destinationId) is not { } d) continue;
            try
            {
                using var s = Storage.Open(d, Persist);
                await s.Download(b.FileName, file, ct);
                if (await FileCrypto.Sha256(file, ct) != b.Sha256) throw new IOException("the file does not match its recorded checksum");
                log($"Downloaded {b.FileName} from {d.Name}.");
                errors.Clear();
                break;
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { errors.Add($"{d.Name}: {Describe(e)}"); File.Delete(file); }
        }
        if (!File.Exists(file)) throw new UserError($"No good copy of {b.FileName} could be downloaded. {string.Join(" ", errors)}");
        if (b.Encrypted)
        {
            var plain = file + ".zip";
            await FileCrypto.Decrypt(file, plain, b.EncryptionPassword, ct);
            File.Delete(file); file = plain;
        }
        var folder = Directory.CreateDirectory(Path.Combine(work, "piece_" + b.Id)).FullName;
        await Task.Run(() => ZipFile.ExtractToDirectory(file, folder), ct); // Refuses entries that point outside the folder.
        File.Delete(file);
        return folder;
    }

    async Task Ship(Job job, string db, BackupRecord current, string payload, string work, Action<string> log, CancellationToken ct)
    {
        var ship = job.LogShipping!;
        var standby = store.Get<Connection>(ship.ConnectionId);
        var target = db + ship.Suffix; var key = $"ship:{job.Id}:{ship.ConnectionId}:{target}";
        Directory.CreateDirectory(work);
        var engine = (SqlServerEngine)Engines.For("sqlserver");

        // Continue from the last applied log if possible. Otherwise start over from the newest full backup.
        List<BackupRecord> plan = [];
        if (store.GetState(key) is { } applied)
        {
            var reached = decimal.Parse(applied, System.Globalization.CultureInfo.InvariantCulture);
            foreach (var b in store.Backups(job.Id, db).Where(b => b.Type == BackupType.Log && Engines.Lsn(b, "lastLsn") > reached).Reverse())
            {
                if (Engines.Lsn(b, "firstLsn") > reached) { applied = null; break; }
                plan.Add(b); reached = Engines.Lsn(b, "lastLsn");
            }
            if (applied != null && plan.Count == 0) return;
            if (applied is null) log($"{db}: the standby missed a log, so it is rebuilt from the newest full backup.");
        }
        else applied = null;
        if (applied is null) plan = Engines.Plan(current, store.Chain(current.ChainId));

        var pieces = new List<RestorePiece>();
        foreach (var b in plan) pieces.Add(new(b, b.Id == current.Id ? Path.GetDirectoryName(payload)! : await Fetch(b, work, _ => { }, ct)));
        store.SetState(key, null); // A failure part way leaves an unknown state, which forces a rebuild.
        await engine.ApplyToStandby(standby, target, pieces, ship.Standby, m => log($"{db}: {m}"), ct);
        store.SetState(key, plan[^1].Meta["lastLsn"]);
        log($"{db}: the standby database {target} on {standby.Name} is up to date.");
    }

    async Task Expire(Job job, JobDestination rule, string db, Action<string> log, List<string> problems, CancellationToken ct)
    {
        if (rule.KeepDays <= 0 && rule.KeepFulls <= 0) return;
        var chains = store.Backups(job.Id, db).Where(b => b.CopyDestinationIds.Contains(rule.DestinationId)).GroupBy(b => b.ChainId)
            .Select(g => g.ToList()).OrderByDescending(g => g[^1].CreatedUtc).ToList(); // Each group is newest first.
        var limit = DateTime.UtcNow.AddDays(-rule.KeepDays);
        // The newest chain always stays. A chain goes as a whole, because its parts depend on each other.
        var expired = chains.Skip(1).Where((g, i) => rule.KeepFulls > 0 && i + 1 >= rule.KeepFulls || rule.KeepDays > 0 && g[0].CreatedUtc < limit).SelectMany(g => g).ToList();
        if (expired.Count == 0) return;
        var destination = store.Get<Destination>(rule.DestinationId);
        try
        {
            using var s = Storage.Open(destination, Persist);
            foreach (var b in expired)
            {
                await s.Delete(b.FileName, ct);
                store.RemoveCopy(b.Id, rule.DestinationId);
                if (store.FindBackup(b.Id) is null) PostgresEngine.ForgetManifest(store.DataDir, b.Id);
            }
            log($"{db}: removed {expired.Count} expired backup file(s) from {destination.Name}.");
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { lock (problems) problems.Add($"{db}: could not remove expired backups from {destination.Name}: {Describe(e)}"); }
    }

    /// <summary>Saves values a destination learned, without undoing edits made in the console meanwhile.</summary>
    public void Persist(Destination d)
    {
        lock (_slots)
        {
            if (store.Find<Destination>(d.Id) is not { } current) return;
            foreach (var key in new[] { "refreshToken", "accessToken", "expires" }) if (d.Get(key) != "") current.Settings[key] = d.Get(key);
            if (current.Get("fingerprint") == "" && d.Get("fingerprint") != "" && current.Get("host") == d.Get("host")) current.Settings["fingerprint"] = d.Get("fingerprint");
            store.Save(current.Id, current);
        }
    }
}
