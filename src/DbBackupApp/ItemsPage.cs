using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static DbBackup.App.Ui;

namespace DbBackup.App;

/// <summary>Sources, storage and alerts share one screen: what is set up on top, everything that can be added below.</summary>
public class ItemsPage<T> : Page where T : ConfigItem, new()
{
    static readonly bool IsSource = typeof(T) == typeof(Connection), IsStorage = typeof(T) == typeof(Destination);
    static readonly string Path = IsSource ? "connections" : IsStorage ? "destinations" : "notifiers";
    static Offer[] Offers => IsSource ? Catalog.Connections : IsStorage ? Catalog.Destinations : Catalog.Notifiers;

    public override async Task<Control> Load()
    {
        var items = await Api.Get<List<T>>(Path); var used = IsStorage ? (await Api.Get<Overview>("overview")).BytesByDestination : [];
        var rows = items.Select(i =>
        {
            var o = Catalog.For(i); bool signIn = KindOf(i.Kind).OAuth;
            var detail = i.Kind switch { "folder" => i.Get("path"), "sqlserver" => i.Get("server"), "files" => "This computer", "email" => "To " + i.Get("to"), "s3" or "b2" or "s3compatible" => i.Get("bucket"), "azure" => i.Get("container"), _ => i.Get("host", i.Get("folder")) };
            return OverviewPage.Pad(Line("Auto,*,Auto,Auto", 14, Badge(o.Icon, o.Color), Col(2, T(i.Name, "b", false), T(o.Title + (detail == "" ? "" : " · " + detail), "dim small", false)),
                signIn && !i.Flag("connected") ? T("Not signed in", "warn b") : IsStorage ? T(Size(used.GetValueOrDefault(i.Id)), "dim") : null,
                Row(6, signIn ? Btn(i.Flag("connected") ? "Sign in again" : "Sign in", () => SignIn(i)) : null, i.Kind == "files" ? null : Btn("Test", async () => { Window.Say($"Testing {i.Name}…"); await Api.Post($"{Path}/{i.Id}/test"); Window.Say($"{i.Name} works."); }),
                    Btn("Edit", () => Open(o, i)), Btn("Delete", () => Window.Confirm($"Delete {i.Name}?", IsStorage ? "Files already stored there stay, but this app can no longer restore from them." : "Jobs that use it must be changed first.", "Delete", () => Api.Delete($"{Path}/{i.Id}")), "danger quiet"))));
        }).ToList();
        var page = Col(22, Col(4, T(IsSource ? "Sources" : IsStorage ? "Storage" : "Alerts", "h1"), T(IsSource ? "The database servers and files that jobs back up." : IsStorage ? "The places where jobs store backups. One job can use several." : "Who hears about successful backups, failures and servers that stop answering.", "dim")));
        if (rows.Count > 0) page.Children.Add(ListCard(rows));
        foreach (var g in Offers.GroupBy(o => o.Group)) page.Children.Add(Col(12, T(rows.Count > 0 || Offers.Length > 5 ? "Add: " + g.Key.ToLowerInvariant() : "Add a channel", "h2"), Wrap(g.Select(o => (Control)Tile(o)))));
        if (!IsSource && !IsStorage) page.Children.Add(await Downtime());
        return page;
    }

    async Task<Control> Downtime()
    {
        var servers = (await Api.Get<List<Connection>>("connections")).Where(c => c.Kind != "files").ToList(); var info = await Api.Get<SettingsInfo>("settings");
        var beat = Text(info.Settings.HeartbeatUrl, "https://");
        return Col(12, T("Downtime alerts", "h2"), ListCard(servers.Select(c =>
            {
                var on = Toggle("Watch " + c.Name, c.Monitor);
                on.IsCheckedChanged += async (_, _) => await Window.Guard(async () => { c.Monitor = on.IsChecked == true; await Api.Put("connections/" + c.Id, c); });
                return OverviewPage.Pad(Line("*,Auto", 12, Col(2, T(c.Name, "b"), T("Alert when this server stops answering, and again when it is back", "dim small")), on));
            }).Append(OverviewPage.Pad(Col(2, T("Backup service", "b"), T("Checked every five minutes by a scheduled task that alerts you if the service stops", "dim small"))))
            .Append(OverviewPage.Pad(Line("*,Auto", 12, Field("Outside monitor address", beat, "Called every minute. A monitoring website can alert you when the calls stop, even if this computer is off."), Btn("Save address", async () => { info.Settings.HeartbeatUrl = beat.Text ?? ""; await Api.Put("settings", info.Settings); Window.Say("Address saved."); }))))));
    }

    static KindInfo KindOf(string kind) => (IsSource ? Schema.Connections : IsStorage ? Schema.Destinations : Schema.Notifiers).First(k => k.Kind == kind);

    public static Button Tile(Offer o)
    {
        var b = Btn(o.Title, () => Open(o, null), "tile");
        b.Content = Line("Auto,*", 12, Badge(o.Icon, o.Color), Col(2, T(o.Title, "b"), T(o.Blurb, "dim small")));
        return b;
    }

    static async Task SignIn(T item)
    {
        MainWindow.OpenBrowser((await Api.Post<JsonElement>($"{Path}/{item.Id}/connect")).GetProperty("url").GetString()!);
        Window.Say("Finish signing in in your browser.");
        for (int i = 0; i < 100; i++)
        {
            await Task.Delay(3000);
            if ((await Api.Get<List<T>>(Path)).FirstOrDefault(x => x.Id == item.Id)?.Flag("connected") != true) continue;
            Window.Say($"{item.Name} is signed in."); await Window.Refresh();
            return;
        }
    }

    static async Task Open(Offer offer, T? existing)
    {
        var kind = KindOf(offer.Kind); var item = existing is null ? new T { Kind = offer.Kind, Name = offer.Title, Settings = new(offer.Preset ?? []) } : Json.Read<T>(Json.Write(existing));
        var name = Text(item.Name); var read = new Dictionary<string, Func<string>>(); var main = Col(16, Field("Name", name)); var extra = Col(16);
        var tools = offer.Tools == "" ? [] : await Api.Get<List<string>>("tools/" + offer.Tools);
        foreach (var f in kind.Fields)
        {
            var value = item.Get(f.Key); Control view;
            if (offer.Hide?.Contains(f.Key) == true) { read[f.Key] = () => item.Get(f.Key); continue; }
            var hint = offer.Preset?.ContainsKey(f.Key) == true && f.Key is "port" or "region" ? "" : f.Hint;
            if (f.Type == "checkbox") { var c = Check(f.Label, value == "true"); read[f.Key] = () => c.IsChecked == true ? "true" : "false"; view = hint == "" ? c : Col(0, c, T(hint, "dim small")); }
            else if (f.Options != null) { var c = Pick(f.Options.Select(o => new Choice(o, Catalog.Word(o))), value); read[f.Key] = c.Value; view = Field(f.Label, c, hint.Replace("windows uses the service account", "").Replace("none sends the password in clear text", "Without TLS, the password is sent in clear text")); }
            else
            {
                if (f.Key == "toolsPath" && tools.Count > 0) hint = "Found on this computer: " + string.Join(", ", tools) + ". Empty uses the first one found";
                var t = Text(value, "", f.Type is "password", f.Type == "secretarea" ? 4 : 1); read[f.Key] = () => t.Text ?? "";
                view = f.Key is "path" or "toolsPath" ? Field(f.Label, Line("*,Auto", 8, t, Btn("Browse", async () => { if (await Window.PickFolder() is { } p) t.Text = p; })), hint) : Field(f.Label, t, hint);
                Avalonia.Automation.AutomationProperties.SetName(t, f.Label);
            }
            (f.Key is "trustCertificate" or "serverBackupDir" or "accessPath" or "toolsPath" or "ssl" or "fingerprint" or "passphrase" || f.Key == "method" ? extra : main).Children.Add(view);
        }
        if (offer.Kind == "files") main.Children.Add(T("You choose the files and folders when you create a job.", "dim"));
        if (extra.Children.Count > 0) main.Children.Add(new Expander { Header = "More options", Content = extra, HorizontalAlignment = HorizontalAlignment.Stretch, IsExpanded = offer.Title is "SQL Server" && existing != null });
        if (kind.OAuth)
        {
            var url = (await Api.Get<SettingsInfo>("settings")).CallbackUrl;
            main.Children.Add(Card(Col(6, T("Before you sign in", "b"), T($"Register an app with {offer.Title.Replace(" Personal", "").Replace(" Business", "")} and give it the redirect address below. Then enter its client ID and secret here.", "dim"), new SelectableTextBlock { Text = url })));
        }
        var checks = new List<(CheckBox Box, Action<bool> Set)>();
        if (item is Connection con && con.Kind != "files") checks.Add((Check("Alert me when this server stops answering", existing is null || con.Monitor), v => con.Monitor = v));
        if (item is Notifier no) { checks.Add((Check("Successful backups", no.OnSuccess), v => no.OnSuccess = v)); checks.Add((Check("Failed backups and problems", no.OnFailure), v => no.OnFailure = v)); checks.Add((Check("Servers or the backup service going down", no.OnDowntime), v => no.OnDowntime = v)); }
        if (checks.Count > 0) main.Children.Add(Col(2, [item is Notifier ? T("Send alerts for", "b") : null, .. checks.Select(c => c.Box)]));
        var result = T("", "dim"); main.Children.Add(result);

        T Collect() { item.Name = name.Text ?? ""; foreach (var (k, get) in read) item.Settings[k] = get(); foreach (var c in checks) c.Set(c.Box.IsChecked == true); return item; }
        void Show(string text, string cls) { result.Text = text; result.Classes.Clear(); result.Classes.Add(cls); }
        Window.Sheet(existing is null ? "Add " + offer.Title : "Edit " + item.Name, main,
            kind.OAuth || offer.Kind == "files" ? null : Btn(item is Notifier ? "Send a test" : "Test", async () =>
            {
                Show("Testing…", "dim");
                try { await Api.Post(Path + "/check", Collect()); Show(item is Notifier ? "The test message was sent." : "It works.", "good"); }
                catch (UserError e) { Show(e.Message, "bad"); }
            }),
            Btn("Save", async () =>
            {
                try { await Api.Save(Path, item.Id, Collect()); } catch (UserError e) { Show(e.Message, "bad"); return; }
                Window.CloseSheet(); Window.Say($"{item.Name} saved."); Window.Go(new ItemsPage<T>());
            }, "main"));
    }
}
