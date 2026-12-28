using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static DbBackup.App.Ui;

namespace DbBackup.App;

public class JobsPage : Page
{
    public override bool Live => true;

    public static string Plan(Job j) => j.Schedules.Count == 0 ? "Runs only when you start it" : string.Join(", ", j.Schedules.Select(s => $"{TypeName(s.Type).ToLowerInvariant()} {Frequency.Describe(s.Cron)}")) is var t ? char.ToUpper(t[0]) + t[1..] : "";

    public override async Task<Control> Load()
    {
        var o = await Api.Get<Overview>("overview"); var sources = await Api.Get<List<Connection>>("connections"); var storage = await Api.Get<List<Destination>>("destinations");
        var head = Line("*,Auto", 12, T("Backup jobs", "h1"), Btn("New job", () => Window.Go(new JobEditor(null)), "main", "plus"));
        if (o.Jobs.Count == 0) return Col(20, head, Card(T("No jobs yet. A job says what to back up, when, and where to store it.", "dim")));
        return Col(14, [head, .. o.Jobs.Select(s =>
        {
            var j = s.Job; var source = sources.FirstOrDefault(c => c.Id == j.ConnectionId);
            var what = source?.Kind == "files" ? j.Paths.Count == 1 ? j.Paths[0] : $"{j.Paths.Count} files and folders" : j.Databases.Contains("*") ? "All databases" : j.Databases.Count == 0 ? "Whole server" : string.Join(", ", j.Databases);
            var chips = Row(6, j.EncryptionPassword != "" ? Chip("AES-256") : null, j.LogShipping != null ? Chip("Log shipping") : null, j.NotifierIds.Count > 0 ? Chip("Alerts on") : Chip("No alerts", "Warn", "#FBF1DD"), !j.Enabled ? Chip("Paused", "Dim", "#E9EEEC") : null);
            Control Fact(string label, string value) => Col(2, T(label, "dim small"), T(value));
            var facts = Line("*,*,*,*", 18, Fact("Backs up", what), Fact("Schedule", Plan(j)), Fact("Stored in", string.Join(", ", j.Destinations.Select(d => storage.FirstOrDefault(x => x.Id == d.DestinationId)?.Name ?? "?"))), Fact("Next run", s.NextUtc is null ? "Not scheduled" : When(s.NextUtc)));
            foreach (var f in facts.Children) f.VerticalAlignment = VerticalAlignment.Top;
            var last = s.Last is { } l ? Btn(Status(l.Status).Text, () => HistoryPage.ShowLog(l.Id), "quiet") : null; if (last != null) last.Content = T($"{Status(s.Last!.Status).Text}, {WhenIn(s.Last.StartedUtc)}", Status(s.Last.Status).Class);
            return (Control)Card(Col(16, Line("Auto,*,Auto,Auto", 14, OverviewPage.SourceBadge(source), Col(5, T(j.Name, "h2", false), chips), last, Row(6, RunButton(j, source), Btn("Edit", () => Window.Go(new JobEditor(j))),
                Btn("Delete", () => Window.Confirm($"Delete {j.Name}?", "Its backups stay stored and can still be restored, but they no longer expire.", "Delete", () => Api.Delete("jobs/" + j.Id)), "danger quiet"))),
                facts, OverviewPage.Strip(s.Days) is var strip && (strip.HorizontalAlignment = HorizontalAlignment.Left) == HorizontalAlignment.Left ? strip : null));
        })]);
    }

    /// <summary>Starts the job. Sources with several backup types ask which one.</summary>
    public static Button RunButton(Job job, Connection? source)
    {
        var types = source is null ? [BackupType.Full] : Catalog.Types(source);
        async Task Run(BackupType t) { var r = await Api.Post<JsonElement>($"jobs/{job.Id}/run", new { type = t }); await HistoryPage.ShowLog(r.GetProperty("runId").GetString()!); }
        if (types.Length == 1) return Btn("Run now", () => Run(types[0]), "", "play");
        var b = new Button { Content = Row(7, Icon("play", 15), T("Run now")) }; Avalonia.Automation.AutomationProperties.SetName(b, "Run now");
        var menu = new MenuFlyout();
        foreach (var t in types) { var m = new MenuItem { Header = TypeName(t) + " backup" }; m.Click += async (_, _) => await Window.Guard(() => Run(t)); menu.Items.Add(m); }
        b.Flyout = menu;
        return b;
    }
}

public class HistoryPage : Page
{
    static string _filter = "";
    public override bool Live => true;
    public override async Task<Control> Load()
    {
        var runs = await Api.Get<List<Run>>("runs?limit=200" + (_filter == "" ? "" : "&status=" + _filter));
        var pick = Pick([new("", "All results"), new("success", "Succeeded"), new("partial", "Finished with problems"), new("failed", "Failed")], _filter); pick.Width = 200;
        Avalonia.Automation.AutomationProperties.SetName(pick, "Filter by result");
        pick.SelectionChanged += async (_, _) => { _filter = pick.Value(); await Window.Refresh(); };
        var rows = runs.Select(r =>
        {
            var b = Btn("Log of " + r.JobName, () => ShowLog(r.Id), "row"); var (text, cls) = Status(r.Status);
            b.Content = Line("170,*,170,180,80", 14, T(When(r.StartedUtc)), T(r.JobName, "b", false), T(r.Action == "restore" ? "Restore" : TypeName(r.Type) + " backup"), T(text, cls + " b"), T(r.EndedUtc is { } e ? Span(e - r.StartedUtc) : "", "dim"));
            return (Control)b;
        }).ToList();
        return Col(18, Line("*,Auto", 12, T("History", "h1"), pick), rows.Count == 0 ? Card(T("Nothing to show yet.", "dim")) : ListCard(rows));
    }
    static string Span(TimeSpan t) => t.TotalMinutes < 1 ? $"{Math.Max(1, (int)t.TotalSeconds)} s" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h {t.Minutes} min";

    public static async Task ShowLog(string id)
    {
        var state = T("", "b"); var info = T("", "dim"); var log = new SelectableTextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, LineHeight = 20 };
        var bar = new ProgressBar { IsIndeterminate = true };
        var stop = Btn("Cancel run", () => Api.Post($"runs/{id}/cancel"), "danger");
        var first = await Api.Get<Run>("runs/" + id);
        Window.Sheet(first.JobName, Col(12, state, info, bar, Card(log, 14)), stop);
        _ = Follow();
        async Task Follow() => await Window.Guard(async () =>
        {
            for (var r = first; ; r = await Api.Get<Run>("runs/" + id))
            {
                var (text, cls) = Status(r.Status); state.Text = text; state.Classes.Clear(); state.Classes.AddRange(["b", cls]);
                info.Text = $"{(r.Action == "restore" ? "Restore" : TypeName(r.Type) + " backup")}, started {WhenIn(r.StartedUtc)}"; log.Text = r.Log == "" ? "Waiting to start…" : r.Log.TrimEnd();
                bar.IsVisible = stop.IsVisible = r.Status == RunStatus.Running;
                if (r.Status != RunStatus.Running) { await Window.Refresh(); return; }
                await Task.Delay(1000);
                if (!Window.SheetOpen || log.Parent is null) return;
            }
        });
    }
}
