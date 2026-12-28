using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static DbBackup.App.Ui;

namespace DbBackup.App;

public class JobEditor(Job? existing) : Page
{
    public override async Task<Control> Load()
    {
        var sources = await Api.Get<List<Connection>>("connections"); var storage = await Api.Get<List<Destination>>("destinations"); var alerts = await Api.Get<List<Notifier>>("notifiers");
        if (sources.Count == 0 || storage.Count == 0)
            return Col(18, T("New job", "h1"), Card(Col(12, T(sources.Count == 0 ? "Add a source first, such as a database server." : "Add storage first, such as a folder or a cloud account.", ""), Btn(sources.Count == 0 ? "Add source" : "Add storage", () => Window.Go(sources.Count == 0 ? new ItemsPage<Connection>() : new ItemsPage<Destination>()), "main"))));
        var job = existing is null ? new Job { Name = "", ConnectionId = sources[0].Id, Schedules = [new() { Cron = "0 2 * * *" }], Destinations = [new() { DestinationId = storage[0].Id, KeepDays = 30 }], NotifierIds = alerts.Select(a => a.Id).ToList() } : Json.Read<Job>(Json.Write(existing));
        var error = T("", "bad b"); var name = Text(job.Name, "For example Nightly sales backup"); Avalonia.Automation.AutomationProperties.SetName(name, "Job name");
        var types = Array.Empty<BackupType>();

        // What
        var source = Pick(sources.Select(c => new Choice(c.Id, c.Name)), job.ConnectionId); var what = new ContentControl(); Func<Task> collect = () => Task.CompletedTask;
        // Schedule
        var schedules = Col(10); var plans = new WrapPanel(); var ship = new ContentControl();
        var badTimes = new HashSet<Schedule>();
        void DrawSchedules()
        {
            badTimes.Clear();
            schedules.Children.Clear();
            foreach (var s in job.Schedules)
            {
                var f = Frequency.Parse(s.Cron); var type = Pick(types.Select(t => new Choice(t.ToString(), TypeName(t))), s.Type.ToString()); var mode = Pick(Frequency.Modes, f.Mode);
                void Set(Frequency x, bool redraw = false) { f = x; s.Cron = x.ToCron(); if (redraw) DrawSchedules(); }
                Avalonia.Automation.AutomationProperties.SetName(type, "Backup type"); Avalonia.Automation.AutomationProperties.SetName(mode, "How often");
                type.SelectionChanged += (_, _) => s.Type = Enum.Parse<BackupType>(type.Value()); mode.SelectionChanged += (_, _) => Set(f with { Mode = mode.Value(), Every = mode.Value() == "hours" ? 1 : 15, Minute = f.Mode is "minutes" ? 0 : f.Minute, Day = mode.Value() == "monthly" ? 1 : 0, Cron = s.Cron }, true);
                Control Wide(Control c, string n, double w) { c.Width = w; Avalonia.Automation.AutomationProperties.SetName(c, n); return c; }
                var detail = Row(8);
                if (f.Mode is "minutes" or "hours") { var e = Pick((f.Mode == "minutes" ? new[] { 5, 10, 15, 20, 30 } : [1, 2, 3, 4, 6, 8, 12]).Append(f.Every).Distinct().Order().Select(n => new Choice(n.ToString(), f.Mode == "minutes" ? $"{n} minutes" : n == 1 ? "1 hour" : $"{n} hours")), f.Every.ToString()); e.SelectionChanged += (_, _) => Set(f with { Every = int.Parse(e.Value()) }); detail.Children.Add(Wide(e, "Interval", 140)); }
                if (f.Mode == "weekly") { var d = Pick(Frequency.WeekDays, f.Day.ToString()); d.SelectionChanged += (_, _) => Set(f with { Day = int.Parse(d.Value()) }); detail.Children.Add(Wide(d, "Day of week", 130)); }
                if (f.Mode == "monthly") { var d = Pick(Enumerable.Range(1, 28).Select(n => new Choice(n.ToString(), "Day " + n)), f.Day.ToString()); d.SelectionChanged += (_, _) => Set(f with { Day = int.Parse(d.Value()) }); detail.Children.Add(Wide(d, "Day of month", 110)); }
                if (f.Mode is "daily" or "weekly" or "monthly") { var t = Text($"{f.Hour:00}:{f.Minute:00}", "hh:mm"); t.TextChanged += (_, _) => { if (TimeOnly.TryParseExact(t.Text, "H:mm", out var v)) { badTimes.Remove(s); Set(f with { Hour = v.Hour, Minute = v.Minute }); } else badTimes.Add(s); }; detail.Children.Add(T("at", "dim")); detail.Children.Add(Wide(t, "Time", 72)); }
                if (f.Mode == "cron") { var c = Text(f.Cron); c.TextChanged += (_, _) => Set(f with { Cron = c.Text ?? "" }); detail.Children.Add(Wide(c, "Cron expression", 200)); }
                schedules.Children.Add(Line("140,170,*,Auto", 8, type, mode, detail, Btn("Remove", () => { job.Schedules.Remove(s); DrawSchedules(); }, "quiet")));
            }
            if (job.Schedules.Count == 0) schedules.Children.Add(T("No schedule. The job runs only when you start it.", "dim"));
        }
        void DrawPlans()
        {
            plans.Children.Clear(); var small = types.Contains(BackupType.Log) ? BackupType.Log : types.Contains(BackupType.Incremental) ? BackupType.Incremental : BackupType.Full;
            void Add(string label, params (BackupType, string)[] rows) { var b = Btn(label, () => { job.Schedules = rows.Select(r => new Schedule { Type = r.Item1, Cron = r.Item2 }).ToList(); DrawSchedules(); }); b.Margin = new(0, 0, 8, 8); plans.Children.Add(b); }
            Add("Full every night", (BackupType.Full, "0 2 * * *"));
            if (types.Contains(BackupType.Differential)) { Add("Weekly full, nightly differential", (BackupType.Full, "0 2 * * 0"), (BackupType.Differential, "0 2 * * 1-6")); Add("Nightly full, logs every 15 minutes", (BackupType.Full, "0 2 * * *"), (BackupType.Log, "*/15 * * * *")); }
            else if (small == BackupType.Incremental) Add("Nightly full, hourly incremental", (BackupType.Full, "0 2 * * *"), (BackupType.Incremental, "0 * * * *"));
            else Add("Full every 6 hours", (BackupType.Full, "0 */6 * * *"));
        }
        void DrawSource()
        {
            var c = sources.First(x => x.Id == source.Value()); job.ConnectionId = c.Id; types = Catalog.Types(c); static List<string> Lines(string? t) => (t ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            foreach (var s in job.Schedules.Where(s => !types.Contains(s.Type))) s.Type = BackupType.Full;
            if (c.Kind == "files")
            {
                var paths = Text(string.Join('\n', job.Paths), "", lines: 4); var skip = Text(string.Join('\n', job.Excludes), "*.tmp", lines: 2);
                void More(IEnumerable<string> p) => paths.Text = string.Join('\n', Lines(paths.Text).Concat(p).Distinct());
                what.Content = Col(14, Field("Files and folders", paths, "One path per line"), Row(8, Btn("Add folder", async () => { if (await Window.PickFolder() is { } p) More([p]); }), Btn("Add files", async () => More(await Window.PickFiles()))), Field("Leave out", skip, "One name pattern or full path per line"));
                collect = () => { job.Databases = []; job.Paths = Lines(paths.Text); job.Excludes = Lines(skip.Text); return Task.CompletedTask; };
            }
            else if (c.Kind == "postgresql" && c.Get("method") == "physical") { what.Content = T("This source backs up the whole PostgreSQL server.", "dim"); collect = () => { job.Databases = []; job.Paths = []; job.Excludes = []; return Task.CompletedTask; }; }
            else
            {
                var all = Check("All databases, including ones added later", existing is null && job.Databases.Count == 0 || job.Databases.Contains("*")); var list = new WrapPanel(); var state = T("Loading databases…", "dim"); var boxes = new List<(string Name, CheckBox Box)>();
                void Fill(IEnumerable<string> names) { foreach (var n in names.Where(n => boxes.All(b => b.Name != n))) { var b = Check(n, job.Databases.Contains(n)); b.Width = 230; boxes.Add((n, b)); list.Children.Add(b); } }
                void Mode() => list.IsVisible = state.IsVisible = all.IsChecked != true;
                all.IsCheckedChanged += (_, _) => Mode(); Mode(); Fill(job.Databases.Where(d => d != "*"));
                _ = Load(); async Task Load() { try { Fill((await Api.Get<System.Text.Json.JsonElement>($"connections/{c.Id}/databases")).GetProperty("databases").EnumerateArray().Select(d => d.GetString()!)); state.Text = boxes.Count == 0 ? "This server has no databases yet." : "Choose the databases to back up."; } catch (Exception e) when (e is UserError or ServiceDown) { state.Text = "The databases could not be listed: " + e.Message; } }
                what.Content = Col(8, all, state, list);
                collect = () => { job.Paths = []; job.Excludes = []; job.Databases = all.IsChecked == true ? ["*"] : boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Name).ToList(); return Task.CompletedTask; };
            }
            // Log shipping only exists for native SQL Server backups.
            if (types.Contains(BackupType.Log))
            {
                var l = job.LogShipping; var on = Check("Keep a standby copy of each database on another server", l != null); var to = Pick(sources.Where(s => s.Kind == "sqlserver" && s.Get("method", "native") == "native").Select(s => new Choice(s.Id, s.Name)), l?.ConnectionId);
                var suffix = Text(l?.Suffix ?? "", "_standby"); var read = Check("Let people read the standby between updates", l?.Standby ?? true); var more = Col(14, Field("Standby server", to), Field("Name ending for the standby database", suffix, "Needed when the standby is on the same server"), read); more.IsVisible = l != null;
                void Save() { job.LogShipping = on.IsChecked == true ? new() { ConnectionId = to.Value(), Suffix = (suffix.Text ?? "").Trim(), Standby = read.IsChecked == true } : null; more.IsVisible = on.IsChecked == true; }
                on.IsCheckedChanged += (_, _) => Save(); to.SelectionChanged += (_, _) => Save(); suffix.TextChanged += (_, _) => Save(); read.IsCheckedChanged += (_, _) => Save();
                ship.Content = Section("ship", "Log shipping", "Restores every log backup to a second server, ready to take over.", Col(12, on, more));
            }
            else { job.LogShipping = null; ship.Content = null; }
            DrawPlans(); DrawSchedules();
        }
        // Storage
        var targets = Col(10);
        void DrawTargets()
        {
            targets.Children.Clear();
            foreach (var d in storage)
            {
                var o = Catalog.For(d); var t = job.Destinations.FirstOrDefault(x => x.DestinationId == d.Id); var on = Check(d.Name, t != null);
                on.IsCheckedChanged += (_, _) => { if (on.IsChecked == true) job.Destinations.Add(new() { DestinationId = d.Id, KeepDays = 30 }); else job.Destinations.RemoveAll(x => x.DestinationId == d.Id); DrawTargets(); };
                Control? keep = null;
                if (t != null)
                {
                    var unit = Pick([new("days", "days"), new("fulls", "full backups"), new("all", "everything")], t.KeepFulls > 0 ? "fulls" : t.KeepDays > 0 ? "days" : "all"); unit.Width = 140; var n = Number(Math.Max(1, t.KeepFulls > 0 ? t.KeepFulls : t.KeepDays), 1); n.IsVisible = unit.Value() != "all";
                    Avalonia.Automation.AutomationProperties.SetName(unit, "Keep unit for " + d.Name); Avalonia.Automation.AutomationProperties.SetName(n, "Keep amount for " + d.Name);
                    void Set() { int v = (int)(n.Value ?? 1); t.KeepDays = unit.Value() == "days" ? v : 0; t.KeepFulls = unit.Value() == "fulls" ? v : 0; n.IsVisible = unit.Value() != "all"; }
                    unit.SelectionChanged += (_, _) => Set(); n.ValueChanged += (_, _) => Set(); keep = Row(8, T("Keep", "dim"), n, unit);
                }
                targets.Children.Add(Line("Auto,*,Auto", 12, Badge(o.Icon, o.Color, 32), on, keep));
            }
        }
        // Encryption and alerts
        var secret = Text(job.EncryptionPassword, "", true); secret.Width = 320; secret.HorizontalAlignment = HorizontalAlignment.Left; var encrypt = Check("Encrypt backups with AES-256", job.EncryptionPassword != ""); var secretBox = Field("Encryption password", secret, "Write it down somewhere else too. Without it, nobody can open these backups on another computer."); secretBox.IsVisible = job.EncryptionPassword != "";
        encrypt.IsCheckedChanged += (_, _) => secretBox.IsVisible = encrypt.IsChecked == true;
        var tell = alerts.Select(a => (a.Id, Box: Check(a.Name, job.NotifierIds.Contains(a.Id)))).ToList();
        var enabled = Check("Run on schedule", job.Enabled); var missed = Check("If the computer was off, run missed backups when it starts", job.RunMissed);

        source.SelectionChanged += (_, _) => DrawSource(); DrawSource(); DrawTargets();
        var save = Btn("Save job", async () =>
        {
            await collect(); error.Text = "";
            job.Name = name.Text ?? ""; job.Enabled = enabled.IsChecked == true; job.RunMissed = missed.IsChecked == true; job.NotifierIds = tell.Where(t => t.Box.IsChecked == true).Select(t => t.Id).ToList(); job.EncryptionPassword = encrypt.IsChecked == true ? secret.Text ?? "" : "";
            try
            {
                if (badTimes.Count > 0) throw new UserError("Enter the time of day like 02:30.");
                if (encrypt.IsChecked == true && job.EncryptionPassword == "") throw new UserError("Enter an encryption password, or turn encryption off.");
                await Api.Save("jobs", job.Id, job);
            }
            catch (UserError e) { error.Text = e.Message; Window.Say(e.Message, true); return; }
            Window.Say($"{job.Name} saved."); Window.Go(new JobsPage());
        }, "main");
        return Col(16, Line("*,Auto", 12, T(existing is null ? "New job" : "Edit " + existing.Name, "h1"), Row(8, Btn("Cancel", () => Window.Go(new JobsPage())), save)), error,
            Section("database", "What to back up", "", Col(16, Line("*,*", 18, Field("Job name", name), Field("Source", source)), what)),
            Section("jobs", "Schedule", "Start from a common plan, then adjust it.", Col(14, plans, schedules, Btn("Add schedule", () => { job.Schedules.Add(new() { Cron = "0 2 * * *" }); DrawSchedules(); }, "", "plus"), Col(0, enabled, missed))),
            Section("storage", "Storage", "Every backup goes to each place you tick. Old backups are removed there, but the newest restorable set always stays.", targets),
            Section("lock", "Encryption", "", Col(12, encrypt, secretBox)),
            Section("bell", "Alerts", "", tell.Count == 0 ? Line("*,Auto", 12, T("Nobody is told when this job fails yet.", "dim"), Btn("Set up alerts", () => Window.Go(new ItemsPage<Notifier>()))) : Wrap(tell.Select(t => (Control)t.Box))), ship);
    }

    static Control Section(string icon, string title, string text, Control body) => Card(Line("250,*", 28, Top(Col(6, Row(9, Icon(icon, 18, "Accent"), T(title, "h2")), text == "" ? null : T(text, "dim small"))), Top(body)), 22);
}
