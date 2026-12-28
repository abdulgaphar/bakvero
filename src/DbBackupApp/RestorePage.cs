using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static DbBackup.App.Ui;

namespace DbBackup.App;

public class RestorePage : Page
{
    static (string, string)? _selected;

    public override async Task<Control> Load()
    {
        var all = await Api.Get<List<BackupRecord>>("backups?limit=5000"); var sources = await Api.Get<List<Connection>>("connections"); var storage = await Api.Get<List<Destination>>("destinations");
        var head = Col(4, T("Restore", "h1"), T("Pick a moment. The full, differential and log backups it needs are restored in the right order for you.", "dim"));
        if (all.Count == 0) return Col(20, head, Card(T("There are no backups yet. They appear here after the first job has run.", "dim")));
        var groups = all.GroupBy(b => (b.JobId, b.Database)).OrderBy(g => g.Key.Database).ToList();
        var current = groups.FirstOrDefault(g => g.Key == _selected) ?? groups[0]; var newest = current.First(); var source = sources.FirstOrDefault(s => s.Id == newest.ConnectionId);
        var list = ListCard(groups.Select(g =>
        {
            var b = Btn("Backups of " + g.Key.Database, async () => { _selected = g.Key; await Window.Refresh(); }, g == current ? "row on" : "row");
            b.Content = Line("Auto,*", 12, OverviewPage.SourceBadge(sources.FirstOrDefault(s => s.Id == g.First().ConnectionId)), Col(2, T(Name(g.First()), "b", false), T($"{g.First().JobName} · {g.Count()} restore points", "dim small", false)));
            return (Control)b;
        }));
        list.VerticalAlignment = VerticalAlignment.Top;
        var points = current.Take(200).Select(b => OverviewPage.Pad(Line("150,118,66,*,Auto", 12, T(When(b.CreatedUtc)), Chip(TypeName(b.Type), b.Type == BackupType.Full ? "Accent" : "Dim", b.Type == BackupType.Full ? "Tint" : "#EDF1EF"), T(Size(b.Size), "dim"),
            T(string.Join(", ", b.CopyDestinationIds.Select(d => storage.FirstOrDefault(x => x.Id == d)?.Name ?? "Removed storage")) + (b.Encrypted ? " · encrypted" : ""), "dim", false), Btn("Restore", () => Open(b, sources)))));
        return Col(20, head, Line("290,*", 20, list, Top(Col(16, Card(Line("*,Auto", 14, Col(3, T(Name(newest), "h2"), T($"Newest backup: {WhenIn(newest.CreatedUtc)}", "dim")), Btn("Restore newest backup", () => Open(newest, sources), "main", "restore"))), ListCard(points)))));
    }
    static string Name(BackupRecord b) => b.Engine == "files" ? "Files of " + b.JobName : b.Database;

    static async Task Open(BackupRecord b, List<Connection> sources)
    {
        if (!(await Api.Get<CodesInfo>("codes")).Ready)
        {
            Window.Sheet("Restore " + Name(b), EmailCodesPage.Missing("Every restore needs a code from your mailbox, so that nobody can overwrite a database unnoticed. Set that up first."));
            return;
        }
        var plan = await Api.Get<List<BackupRecord>>($"backups/{b.Id}/plan"); bool physical = b.Meta.GetValueOrDefault("method") == "physical", files = b.Engine == "files";
        var to = Pick(sources.Where(s => s.Kind == b.Engine).Select(s => new Choice(s.Id, s.Name)), b.ConnectionId); var original = new RadioButton { Content = "Replace the original database", GroupName = "where" }; var copy = new RadioButton { Content = "Restore as a copy, and leave the original alone", GroupName = "where", IsChecked = true };
        var db = Text(b.Database + "_restored"); var path = Text(); var stop = Text("", DateTime.Now.ToString("yyyy-MM-dd HH:mm")); var over = Check("Overwrite files that already exist", false); var owners = Check("Leave out original owners and permissions", false); var dbField = Field("Name of the copy", db);
        copy.IsCheckedChanged += (_, _) => dbField.IsVisible = copy.IsChecked == true;
        var error = T("", "bad"); bool canStop = b.Type == BackupType.Log || b.Engine == "mysql" && b.Type == BackupType.Incremental;
        var steps = Col(6, plan.Select((p, i) => (Control)Line("22,150,*", 8, T($"{i + 1}", "dim"), T(TypeName(p.Type)), T(When(p.CreatedUtc), "dim"))).ToArray());
        Avalonia.Automation.AutomationProperties.SetName(path, "Restore into folder");
        Window.Sheet("Restore " + Name(b), Col(18, T("State of " + WhenIn(b.CreatedUtc), "dim"),
            files ? null : Field(physical ? "PostgreSQL tools from" : "Server", to),
            files || physical ? Field("Restore into folder", Line("*,Auto", 8, path, Btn("Browse", async () => { if (await Window.PickFolder() is { } p) path.Text = p; })), physical ? "An empty folder on this computer. It becomes a PostgreSQL data directory that you start yourself." : "") : Col(8, copy, original, dbField),
            files ? over : null, b.Engine == "postgresql" && !physical ? owners : null,
            canStop ? Field("Stop at an earlier moment (optional)", stop, "Database server time. Leaves out changes made after it, such as an accidental delete.") : null,
            Card(Col(10, T(plan.Count == 1 ? "Uses 1 backup" : $"Uses {plan.Count} backups, in this order", "b"), steps), 14), T("Everything is downloaded and checked before the target is changed.", "dim small"), error),
            Btn("Cancel", Window.CloseSheet), Btn("Continue", async () =>
            {
                error.Text = ""; DateTime? at = null;
                try
                {
                    if (canStop && !string.IsNullOrWhiteSpace(stop.Text)) at = DateTime.TryParse(stop.Text, out var d) ? DateTime.SpecifyKind(d, DateTimeKind.Unspecified) : throw new UserError("Enter the stop time like 2026-01-31 14:05.");
                    bool replace = original.IsChecked == true;
                    await Confirm(b, new RestoreRequest { ConnectionId = files ? b.ConnectionId : to.Value(), TargetDatabase = replace ? b.Database : db.Text, Overwrite = files ? over.IsChecked == true : replace, TargetPath = string.IsNullOrWhiteSpace(path.Text) ? null : path.Text, StopAt = at, IgnoreOwners = owners.IsChecked == true });
                }
                catch (UserError e) { error.Text = e.Message; }
            }, "main"));
    }

    /// <summary>Second step. The emailed code covers exactly the restore that was entered.</summary>
    static async Task Confirm(BackupRecord b, RestoreRequest request)
    {
        var code = Text("", "Six digits, or a recovery code"); var info = T("Sending a code…", "dim"); var error = T("", "bad");
        async Task Send()
        {
            error.Text = "";
            try { info.Text = $"We sent a code to {(await Api.Post<CodesInfo>($"backups/{b.Id}/restore/code", request)).SentTo}. It works for ten minutes. A recovery code works too."; }
            catch (UserError e) { info.Text = "You can enter a recovery code instead of an emailed code."; error.Text = e.Message; }
        }
        Window.Sheet("Confirm the restore", Col(18, info, Field("Code", code), error), Btn("Cancel", Window.CloseSheet), Btn("Send a new code", Send), Btn("Restore", async () =>
        {
            error.Text = ""; request.Code = code.Text;
            try { await HistoryPage.ShowLog((await Api.Post<JsonElement>($"backups/{b.Id}/restore", request)).GetProperty("runId").GetString()!); }
            catch (UserError e) { error.Text = e.Message; }
        }, "main"));
        await Send();
    }
}
