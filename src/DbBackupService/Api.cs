using System.Collections.Concurrent;
using System.Reflection;

namespace DbBackup;

public static class Api
{
    record Login(string Password);
    record LoginCode(string? Ticket, string? Code);
    record CodeSetup(Notifier Mail, string? CurrentCode);
    record Code(string? Value);
    record RunBody(BackupType Type);
    record WebAccess(bool Enabled, string? Password);
    static readonly ConcurrentDictionary<string, DateTime> Sessions = new();
    static readonly ConcurrentDictionary<string, (string DestinationId, string Redirect, DateTime Expires)> SignIns = new();
    static readonly ConcurrentDictionary<string, DateTime> Tickets = new();
    static readonly Queue<DateTime> FailedLogins = new();

    static string HashKey(string key) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

    /// <summary>Marks connections that arrived over the local channel, which only administrators can open.</summary>
    public const string LocalChannel = "local-channel";
    static bool IsLocal(HttpContext x) => x.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature>()?.Items.ContainsKey(LocalChannel) == true;

    static bool SignedIn(HttpContext x, Store store)
    {
        if (IsLocal(x)) return true;
        if (x.Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer "))
            return store.GetState("apikey") is { } k && HashKey(h[7..].Trim()) == k;
        if (!store.Settings.WebAccess || !x.Request.Cookies.TryGetValue("session", out var id) || !Sessions.TryGetValue(id, out var until) || until < DateTime.UtcNow) return false;
        // Another site cannot add this header, so it cannot act with the user's cookie.
        if (!HttpMethods.IsGet(x.Request.Method) && x.Request.Headers["X-Requested-With"] != "console") return false;
        Sessions[id] = DateTime.UtcNow.AddHours(12);
        return true;
    }

    public static void Map(WebApplication app, Store store, string callbackUrl)
    {
        app.Use(async (x, next) =>
        {
            x.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'";
            x.Response.Headers.XContentTypeOptions = "nosniff";
            x.Response.Headers.CacheControl = "no-store";
            try
            {
                if (x.Request.Path.StartsWithSegments("/api") && x.Request.Path != "/api/v1/login" && x.Request.Path != "/api/v1/login/code" && !SignedIn(x, store))
                { x.Response.StatusCode = 401; await x.Response.WriteAsJsonAsync(new { error = "Sign in first." }); return; }
                await next();
            }
            catch (Exception e) when (!x.Response.HasStarted && !x.RequestAborted.IsCancellationRequested)
            {
                bool expected = e is UserError or BadHttpRequestException or Cronos.CronFormatException;
                if (!expected) app.Logger.LogError(e, "{Path} failed", x.Request.Path);
                x.Response.StatusCode = expected ? 400 : 502;
                await x.Response.WriteAsJsonAsync(new { error = e.Message });
            }
        });

        app.MapGet("/", () => !store.Settings.WebAccess ? Results.Text("Web access is off. Turn it on in the desktop app, under Web access.") : Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!, "text/html; charset=utf-8"));
        app.MapGet("/healthz", () => new { status = "ok", version = Updater.Current.ToString(3) });

        var api = app.MapGroup("/api/v1");
        api.MapPost("/login", async (Login body, EmailCodes codes, CancellationToken ct) =>
        {
            if (!store.Settings.WebAccess || store.GetState("password") is not { } password) return Results.Json(new { error = "Web access is off. Turn it on in the desktop app, under Web access." }, statusCode: 403);
            lock (FailedLogins)
            {
                while (FailedLogins.TryPeek(out var t) && t < DateTime.UtcNow.AddMinutes(-5)) FailedLogins.Dequeue();
                if (FailedLogins.Count >= 10) return Results.Json(new { error = "Too many wrong passwords. Wait five minutes." }, statusCode: 429);
                if (!Passwords.Verify(body.Password ?? "", password)) { FailedLogins.Enqueue(DateTime.UtcNow); return Results.Json(new { error = "Wrong password." }, statusCode: 401); }
            }
            if (codes.Settings is null) return Results.Json(new { error = EmailCodes.NotSet }, statusCode: 403);
            foreach (var old in Tickets.Where(t => t.Value < DateTime.UtcNow)) Tickets.TryRemove(old.Key, out _);
            var ticket = Passwords.NewToken(); Tickets[ticket] = DateTime.UtcNow.AddMinutes(10);
            string? problem = null;
            // Without mail, a recovery code still works, so the second step opens anyway.
            try { await codes.Send("login:" + ticket, "sign in to web access", ct); } catch (UserError e) { problem = e.Message; }
            return Results.Ok(new { ticket, sentTo = codes.Hint, problem });
        });
        api.MapPost("/login/code", (LoginCode body, EmailCodes codes, HttpContext x) =>
        {
            if (!store.Settings.WebAccess || body.Ticket is not { } ticket || !Tickets.TryGetValue(ticket, out var until) || until < DateTime.UtcNow) return Results.Json(new { error = "Start again with your password." }, statusCode: 401);
            codes.Use("login:" + ticket, body.Code);
            Tickets.TryRemove(ticket, out _);
            foreach (var old in Sessions.Where(s => s.Value < DateTime.UtcNow)) Sessions.TryRemove(old.Key, out _);
            var id = Passwords.NewToken();
            Sessions[id] = DateTime.UtcNow.AddHours(12);
            x.Response.Cookies.Append("session", id, new() { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = x.Request.IsHttps, Path = "/" });
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/logout", (HttpContext x) => { if (x.Request.Cookies.TryGetValue("session", out var id)) Sessions.TryRemove(id, out _); return new { ok = true }; });
        api.MapGet("/schema", () => new { connections = Schema.Connections, destinations = Schema.Destinations, notifiers = Schema.Notifiers });

        Items<Connection>("connections", id => store.All<Job>().FirstOrDefault(j => j.ConnectionId == id || j.LogShipping?.ConnectionId == id));
        Items<Destination>("destinations", id => store.All<Job>().FirstOrDefault(j => j.Destinations.Any(d => d.DestinationId == id)));
        Items<Notifier>("notifiers", id => store.All<Job>().FirstOrDefault(j => j.NotifierIds.Contains(id)));

        api.MapPost("/connections/{id}/test", async (string id, CancellationToken ct) => { var c = store.Get<Connection>(id); await Engines.For(c.Kind).Test(c, ct); return new { ok = true }; });
        api.MapGet("/connections/{id}/databases", async (string id, CancellationToken ct) =>
        { var c = store.Get<Connection>(id); var e = Engines.For(c.Kind); return new { databases = await e.ListDatabases(c, ct), types = e.Types(c) }; });
        api.MapPost("/destinations/{id}/test", async (string id, JobRunner runner, CancellationToken ct) =>
        { await Storage.Test(store.Get<Destination>(id), runner.Persist, Path.Combine(store.DataDir, "test"), ct); return new { ok = true }; });
        api.MapPost("/notifiers/{id}/test", async (string id, CancellationToken ct) =>
        { await Notifications.Send(store.Get<Notifier>(id), new(NoticeKind.Success, "Test from Bakvero", $"Notifications from {Environment.MachineName} work."), ct); return new { ok = true }; });

        api.MapPost("/destinations/{id}/connect", (string id) =>
        {
            var d = store.Get<Destination>(id);
            var redirect = callbackUrl; var state = Passwords.NewToken();
            var url = OAuthProvider.For(d.Kind).SignInUrl(d, redirect, state);
            SignIns[state] = (id, redirect, DateTime.UtcNow.AddMinutes(15));
            return new { url };
        });
        // The provider sends the browser here without our strict cookie. The one-time state value proves the sign-in began in the console.
        app.MapGet("/oauth/callback", async (string? code, string? state, string? error, CancellationToken ct) =>
        {
            string text;
            if (state is null || !SignIns.TryRemove(state, out var s) || s.Expires < DateTime.UtcNow) text = "This sign-in link has expired. Start again from the console.";
            else if (code is null) text = "The provider refused the sign-in: " + error;
            else
            {
                var d = store.Get<Destination>(s.DestinationId);
                await CloudDrive.Exchange(d, new() { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = s.Redirect }, ct);
                if (d.Get("refreshToken") == "") text = "The provider did not allow lasting access. Check the app's settings with the provider.";
                else { CloudDrive.Forget(d.Id); store.Save(d.Id, d); text = "The account is connected. You can close this tab."; }
            }
            return Results.Content($"<!doctype html><meta charset=utf-8><title>Sign-in</title><p>{System.Net.WebUtility.HtmlEncode(text)}</p>", "text/html");
        });

        // Checks settings from a form before they are saved.
        api.MapPost("/connections/check", async (Connection c, CancellationToken ct) => { Schema.Merge(c, store.Find<Connection>(c.Id)); var e = Engines.For(c.Kind); await e.Test(c, ct); return new { databases = await e.ListDatabases(c, ct) }; });
        api.MapPost("/destinations/check", async (Destination d, CancellationToken ct) => { Schema.Merge(d, store.Find<Destination>(d.Id)); await Storage.Test(d, _ => { }, Path.Combine(store.DataDir, "test"), ct); return new { ok = true }; });
        api.MapPost("/notifiers/check", async (Notifier n, CancellationToken ct) => { Schema.Merge(n, store.Find<Notifier>(n.Id)); await Notifications.Send(n, new(NoticeKind.Success, "Test from Bakvero", $"Notifications from {Environment.MachineName} work."), ct); return new { ok = true }; });
        api.MapGet("/tools/{family}", (string family) => Tool.Folders(family));
        api.MapGet("/overview", () =>
        {
            const int days = 14;
            var today = DateTime.Today; var since = today.AddDays(1 - days).ToUniversalTime();
            var recent = store.Runs(null, 100_000, fromUtc: since).Where(r => r.Action == "backup" && r.Status is not (RunStatus.Running or RunStatus.Skipped)).ToLookup(r => r.JobId);
            var backups = store.Backups();
            static int Rank(RunStatus s) => s switch { RunStatus.Failed => 2, RunStatus.Partial => 1, _ => 0 };
            return new Overview
            {
                Jobs = store.All<Job>().OrderBy(j => j.Name).Select(j => new JobStatus
                {
                    Job = Mask(j), NextUtc = j.Enabled ? j.Schedules.Select(s => Scheduler.Next(s.Cron, DateTime.UtcNow)).Min() : null,
                    Last = store.Runs(j.Id, 1).Select(r => { r.Log = ""; return r; }).FirstOrDefault(),
                    Days = Enumerable.Range(0, days).Select(i => recent[j.Id].Where(r => r.StartedUtc.ToLocalTime().Date == today.AddDays(i + 1 - days)).Select(r => (RunStatus?)r.Status).OrderByDescending(s => Rank(s!.Value)).FirstOrDefault()).ToList(),
                }).ToList(),
                Servers = store.All<Connection>().Where(c => c.Kind != "files").OrderBy(c => c.Name).Select(c => new ServerStatus { Id = c.Id, Name = c.Name, Kind = c.Kind, Monitored = c.Monitor, DownSinceUtc = c.Monitor ? store.GetTime("down:" + c.Id) : null }).ToList(),
                Databases = backups.Where(b => b.Engine != "files").DistinctBy(b => (b.ConnectionId, b.Database)).Count(), Backups = backups.Count, StoredBytes = backups.Sum(b => b.Size * b.CopyDestinationIds.Count),
                BytesByDestination = backups.SelectMany(b => b.CopyDestinationIds.Select(d => (d, b.Size))).GroupBy(x => x.d).ToDictionary(g => g.Key, g => g.Sum(x => x.Size)),
            };
        });

        api.MapGet("/jobs", (JobRunner _) => store.All<Job>().OrderBy(j => j.Name).Select(j => new { job = Mask(j), next = j.Enabled ? j.Schedules.Select(s => Scheduler.Next(s.Cron, DateTime.UtcNow)).Min() : null, last = store.Runs(j.Id, 1).Select(Brief).FirstOrDefault() }));
        api.MapPost("/jobs", (Job j) => { j.Id = Store.NewId(); Check(j, null); store.Save(j.Id, j); return Mask(j); });
        api.MapPut("/jobs/{id}", (string id, Job j) => { var old = store.Get<Job>(id); j.Id = id; Check(j, old); store.Save(id, j); return Mask(j); });
        api.MapDelete("/jobs/{id}", (string id) => { store.Remove<Job>(id); return new { ok = true }; });
        api.MapPost("/jobs/{id}/run", (string id, RunBody? body, JobRunner runner) => new { runId = runner.StartBackup(store.Get<Job>(id), body?.Type ?? BackupType.Full, "manual") });

        api.MapGet("/runs", (string? jobId, string? status, int? limit, DateTimeOffset? from, DateTimeOffset? to) => store.Runs(jobId, Math.Clamp(limit ?? 100, 1, 1000), Enum.TryParse<RunStatus>(status, true, out var s) ? s.ToString() : null, from?.UtcDateTime, to?.UtcDateTime).Select(Brief));
        api.MapGet("/runs/{id}", (string id) => store.FindRun(id) ?? throw new UserError("The run was not found."));
        api.MapPost("/runs/{id}/cancel", (string id, JobRunner runner) => runner.Cancel(id) ? new { ok = true } : throw new UserError("That run is not active."));

        api.MapGet("/backups", (string? jobId, string? database, int? limit) => store.Backups(jobId, database, Math.Clamp(limit ?? 200, 1, 5000)));
        api.MapGet("/backups/{id}/plan", (string id) => { var b = Backup(id); return Engines.Plan(b, store.Chain(b.ChainId)); });
        api.MapPost("/backups/{id}/restore", async (string id, RestoreRequest r, JobRunner runner, EmailCodes codes, CancellationToken ct) =>
        {
            var b = Backup(id); _ = codes.Required;
            var (how, giveBack) = codes.Use(RestoreKey(b, r), r.Code);
            r.ApprovedBy = how;
            try { return new { runId = await runner.StartRestore(b, r, ct) }; } catch { giveBack(); throw; }
        });
        // The code covers exactly this restore. Another target or option needs a new code.
        api.MapPost("/backups/{id}/restore/code", async (string id, RestoreRequest r, EmailCodes codes, CancellationToken ct) =>
        {
            var b = Backup(id); _ = codes.Required;
            var server = store.Get<Connection>(string.IsNullOrEmpty(r.ConnectionId) ? b.ConnectionId : r.ConnectionId).Name;
            var target = r.TargetPath is { Length: > 0 } ? $"the folder {r.TargetPath}" : $"{(string.IsNullOrWhiteSpace(r.TargetDatabase) ? b.Database : r.TargetDatabase)} on {server}";
            await codes.Send(RestoreKey(b, r), $"restore {(b.Engine == "files" ? "files" : b.Database)} of job {b.JobName}, state of {b.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}, into {target}{(r.Overwrite ? ", REPLACING what is there" : "")}", ct);
            return new { sentTo = codes.Hint };
        });
        static string RestoreKey(BackupRecord b, RestoreRequest r) => "restore:" + HashKey(Json.Write(new { b.Id, r.ConnectionId, r.TargetDatabase, r.Overwrite, r.TargetPath, r.StopAt, r.IgnoreOwners }));

        api.MapGet("/codes", (HttpContext x, EmailCodes codes) => new { ready = codes.Settings != null, sentTo = codes.Hint, recoveryLeft = codes.Settings?.RecoveryHashes.Count ?? 0, mail = IsLocal(x) && codes.Settings is { } s ? Schema.Masked(s.Mail) : null });
        api.MapPost("/codes/change", async (HttpContext x, EmailCodes codes, CancellationToken ct) => { Local(x); await codes.Send("change", "change where backup codes are sent", ct); return new { sentTo = codes.Hint }; });
        api.MapPost("/codes/setup", async (CodeSetup body, HttpContext x, EmailCodes codes, CancellationToken ct) => { Local(x); await codes.StartSetup(body.Mail, body.CurrentCode, ct); return new { ok = true }; });
        api.MapPost("/codes/confirm", (Code body, HttpContext x, EmailCodes codes) => { Local(x); return new { recovery = codes.FinishSetup(body.Value) }; });
        static void Local(HttpContext x) { if (!IsLocal(x)) throw new UserError("Email codes are set up in the desktop app."); }

        api.MapGet("/settings", () => new { settings = store.Settings, callbackUrl, webUrl = new Uri(callbackUrl).GetLeftPart(UriPartial.Authority), hasPassword = store.GetState("password:chosen") != null, dataDir = store.DataDir, version = Updater.Current.ToString(3), hasApiKey = store.GetState("apikey") != null });
        api.MapPut("/settings", (AppSettings s) =>
        {
            foreach (var url in new[] { s.HeartbeatUrl, s.UpdateManifestUrl }.Where(u => u != ""))
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new UserError($"{url} is not a web address.");
            if (s.TempFolder != "" && !Path.IsPathFullyQualified(s.TempFolder)) throw new UserError("Enter the full path of the work folder.");
            s.WebAccess = store.Settings.WebAccess;
            store.Save("main", s); return new { ok = true };
        });
        api.MapPost("/settings/web", (WebAccess w, HttpContext x, EmailCodes codes) =>
        {
            if (!IsLocal(x)) throw new UserError("Web access is changed in the desktop app.");
            if (w.Enabled) _ = codes.Required;
            if (w.Enabled && !string.IsNullOrEmpty(w.Password))
            {
                if (w.Password.Length < 10) throw new UserError("Use a password of at least 10 characters.");
                store.SetState("password", Passwords.Hash(w.Password));
                store.SetState("password:chosen", "1");
            }
            else if (w.Enabled && store.GetState("password:chosen") is null) throw new UserError("Choose a password for web access.");
            Sessions.Clear(); Tickets.Clear();
            var s = store.Settings; s.WebAccess = w.Enabled; store.Save("main", s);
            return new { ok = true };
        });
        api.MapPost("/settings/apikey", () => { var key = Passwords.NewToken(); store.SetState("apikey", HashKey(key)); return new { key }; });
        api.MapDelete("/settings/apikey", () => { store.SetState("apikey", null); return new { ok = true }; });
        api.MapPost("/updates/check", async (Updater u, CancellationToken ct) => { var m = await u.Check(ct); return new { available = m?.Version }; });
        api.MapPost("/updates/install", async (Updater u, CancellationToken ct) => { await u.Install(await u.Check(ct) ?? throw new UserError("This is already the newest version."), ct); return new { ok = true }; });

        BackupRecord Backup(string id) => store.FindBackup(id) ?? throw new UserError("The backup was not found. It may have expired.");

        void Items<T>(string path, Func<string, Job?> usedBy) where T : ConfigItem
        {
            api.MapGet("/" + path, () => store.All<T>().OrderBy(i => i.Name).Select(Schema.Masked));
            api.MapPost("/" + path, (T item) => { item.Id = Store.NewId(); Schema.Merge(item, null); store.Save(item.Id, item); return Schema.Masked(item); });
            api.MapPut("/" + path + "/{id}", (string id, T item) => { item.Id = id; Schema.Merge(item, store.Get<T>(id)); store.Save(id, item); CloudDrive.Forget(id); return Schema.Masked(item); });
            api.MapDelete("/" + path + "/{id}", (string id) =>
            {
                if (usedBy(id) is { } job) throw new UserError($"The job \"{job.Name}\" still uses this.");
                store.Remove<T>(id); return new { ok = true };
            });
        }

        void Check(Job j, Job? old)
        {
            if (string.IsNullOrWhiteSpace(j.Name)) throw new UserError("Enter a name for the job.");
            if (j.EncryptionPassword == Schema.Mask) j.EncryptionPassword = old?.EncryptionPassword ?? "";
            var c = store.Get<Connection>(j.ConnectionId);
            if (j.Destinations.Count == 0) throw new UserError("Choose at least one destination.");
            if (j.Destinations.DistinctBy(d => d.DestinationId).Count() != j.Destinations.Count) throw new UserError("A destination is listed twice.");
            foreach (var d in j.Destinations) store.Get<Destination>(d.DestinationId);
            foreach (var n in j.NotifierIds) store.Get<Notifier>(n);
            if (c.Kind == "files") { if (j.Paths.Count == 0) throw new UserError("Add at least one file or folder."); }
            else if (j.Databases.Count == 0 && !(c.Kind == "postgresql" && c.Get("method") == "physical")) throw new UserError("Choose at least one database.");
            var types = Engines.For(c.Kind).Types(c);
            foreach (var s in j.Schedules)
            {
                try { Scheduler.Next(s.Cron, DateTime.UtcNow); } catch (Cronos.CronFormatException) { throw new UserError($"\"{s.Cron}\" is not a valid schedule."); }
                if (!types.Contains(s.Type)) throw new UserError($"This connection does not support {s.Type.ToString().ToLowerInvariant()} backups.");
            }
            if (j.LogShipping is { } ship)
            {
                if (c.Kind != "sqlserver" || !types.Contains(BackupType.Log)) throw new UserError("Log shipping needs a SQL Server connection that uses native backups.");
                var standby = store.Get<Connection>(ship.ConnectionId);
                if (standby.Kind != "sqlserver") throw new UserError("The standby connection must be a SQL Server.");
                if (ship.Suffix == "" && standby.Get("server").Equals(c.Get("server"), StringComparison.OrdinalIgnoreCase)) throw new UserError("Add a suffix, because the standby is on the same server.");
            }
        }
    }

    static Job Mask(Job j) { var c = Json.Read<Job>(Json.Write(j)); if (c.EncryptionPassword != "") c.EncryptionPassword = Schema.Mask; return c; }
    static object Brief(Run r) => new { r.Id, r.JobId, r.JobName, r.Action, r.Trigger, r.Type, r.Status, r.StartedUtc, r.EndedUtc, r.Error };
}
