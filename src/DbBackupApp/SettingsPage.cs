using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using static DbBackup.App.Ui;

namespace DbBackup.App;

public class SettingsPage : Page
{
    internal static Control Section(string title, string text, params Control?[] body) { var left = Col(5, T(title, "h2"), T(text, "dim small")); left.VerticalAlignment = VerticalAlignment.Top; return Card(Line("250,*", 28, left, Col(14, body)), 22); }

    public override async Task<Control> Load()
    {
        var info = await Api.Get<SettingsInfo>("settings"); var s = info.Settings;
        var temp = Text(s.TempFolder); var days = Number(s.HistoryDays);
        var manifest = Text(s.UpdateManifestUrl, "https://"); var key = Text(s.UpdatePublicKeyPem, "", lines: 4); var auto = Check("Install updates automatically", s.AutoUpdate); var support = Text(s.SupportEmail, "support@example.com");
        async Task Save() { s.TempFolder = temp.Text ?? ""; s.HistoryDays = (int)(days.Value ?? 0); s.UpdateManifestUrl = manifest.Text ?? ""; s.UpdatePublicKeyPem = key.Text ?? ""; s.AutoUpdate = auto.IsChecked == true; s.SupportEmail = support.Text ?? ""; await Api.Put("settings", s); }
        return Col(16, T("Settings", "h1"),
            Section("Backups", "", Field("Work folder", Line("*,Auto", 8, temp, Btn("Browse", async () => { if (await Window.PickFolder() is { } p) temp.Text = p; })), $"Needs free space for one uncompressed backup. Empty uses {info.DataDir}"), Field("Keep history for this many days", days, "0 keeps it forever"), Btn("Save backup settings", async () => { await Save(); Window.Say("Settings saved."); }, "main")),
            Section("API key", "Lets your own programs run backups and read the history.", T(info.HasApiKey ? "A key exists. Creating a new one stops the old one." : "No key yet.", "dim"), Row(8, Btn("Create key", async () =>
            { var k = (await Api.Post<JsonElement>("settings/apikey")).GetProperty("key").GetString()!; Window.Sheet("New API key", Col(12, T("Copy it now. It is not shown again."), Card(new SelectableTextBlock { Text = k, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, 14)), Btn("Copy", async () => { if (Window.Clipboard is { } c) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(c, k); Window.Say("Copied."); }, "main")); }),
                info.HasApiKey ? Btn("Remove key", async () => { await Api.Delete("settings/apikey"); await Window.Refresh(); }, "danger quiet") : null)),
            Section("Updates", $"Version {info.Version} is installed.", Field("Update address", manifest), Field("Public key", key, "Only updates signed with the matching private key are installed"), auto,
                Row(8, Btn("Save update settings", async () => { await Save(); Window.Say("Settings saved."); }, "main"), Btn("Check now", async () => { var v = (await Api.Post<JsonElement>("updates/check")).GetProperty("available"); if (v.ValueKind == JsonValueKind.Null) Window.Say("This is the newest version."); else Window.Confirm($"Version {v} is available", "The service restarts during the update. Close this app when Windows asks.", "Install update", () => Api.Post("updates/install")); }))),
            Section("Support", "", Field("Support email", support, "Shown to the people who use this app"), Row(8, Btn("Save support address", async () => { await Save(); await Window.Refresh(); }), s.SupportEmail == "" ? null : Btn("Write to support", () => MainWindow.OpenBrowser("mailto:" + s.SupportEmail), "", "mail"))));
    }
}

public class WebAccessPage : Page
{
    public override async Task<Control> Load()
    {
        var info = await Api.Get<SettingsInfo>("settings"); bool on = info.Settings.WebAccess; var codes = await Api.Get<CodesInfo>("codes");
        var password = Text("", "At least 10 characters", true); var again = Text("", "", true);
        async Task Set(bool enabled, string text, string done)
        {
            await Api.Post("settings/web", new { enabled, password = text }); Window.Say(done); await Window.Refresh();
        }
        async Task SavePassword()
        {
            if (password.Text is not { Length: >= 10 }) throw new UserError("Use a password of at least 10 characters.");
            if (password.Text != again.Text) throw new UserError("The two passwords are different.");
            await Set(true, password.Text, on ? "Password changed. Sign in again in every browser." : "Web access is on.");
        }
        return Col(16, Col(4, T("Web access", "h1"), T("Manage backups in a browser, protected by a password and an emailed code. This app itself needs no password.", "dim")),
            codes.Ready ? null : EmailCodesPage.Missing("Each sign-in also needs a code from your mailbox. Set that up before you turn on web access."),
            SettingsPage.Section(on ? "Web access is on" : "Web access is off", on ? $"Sign in with this password and the code sent to {codes.SentTo}." : "Set a password to turn it on.",
                on ? Field("Address on this computer", Line("*,Auto,Auto", 8, new SelectableTextBlock { Text = info.WebUrl, VerticalAlignment = VerticalAlignment.Center }, Btn("Open in browser", () => MainWindow.OpenBrowser(info.WebUrl), "main"), Btn("Turn off", () => Set(false, "", "Web access is off."), "danger quiet"))) : null,
                Field(on ? "New password" : "Password", password), Field("Repeat the password", again),
                Row(8, Btn(on ? "Change password" : "Turn on web access", SavePassword, on ? "" : "main"), !on && info.HasPassword ? Btn("Turn on with the last password", () => Set(true, "", "Web access is on.")) : null)));
    }
}
