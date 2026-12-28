using System.Text.Json;
using Avalonia.Controls;
using static DbBackup.App.Ui;

namespace DbBackup.App;

/// <summary>Sets up the mailbox that receives one-time codes for restores and web sign-in.</summary>
public class EmailCodesPage : Page
{
    static readonly string[] Shown = ["host", "port", "security", "user", "password", "from", "to"];

    /// <summary>Shown where codes are needed but not set up.</summary>
    public static Control Missing(string why) => Card(Col(12, T("Email codes are not set up", "h2"), T(why, "dim"), Row(0, Btn("Set up email codes", () => { Window.CloseSheet(); Window.Go(new EmailCodesPage()); }, "main", "mail"))));

    public override async Task<Control> Load()
    {
        var codes = await Api.Get<CodesInfo>("codes");
        var head = Col(4, T("Email codes", "h1"), T("Every restore and every web sign-in needs a one-time code from your mailbox.", "dim"));
        if (!codes.Ready) return Col(16, head, await Form(null));
        return Col(16, head,
            SettingsPage.Section("Codes are on", "A code works once, for ten minutes, and only for the action it was sent for.", T($"Codes go to {codes.Mail?.Get("to")}", "b"), T($"{codes.RecoveryLeft} of 8 recovery codes are left.", codes.RecoveryLeft > 2 ? "dim" : "bad"),
                Row(8, Btn("Change address or mail server", Change))));
    }

    /// <summary>The old mailbox, or a recovery code, must agree to a change. Otherwise anybody at this computer could redirect the codes.</summary>
    static async Task Change()
    {
        var code = Text("", "Six digits, or a recovery code"); var info = T("Sending a code…", "dim"); var error = T("", "bad");
        Window.Sheet("Change email codes", Col(18, info, Field("Code", code), error), Btn("Cancel", Window.CloseSheet), Btn("Continue", async () =>
        {
            if (string.IsNullOrWhiteSpace(code.Text)) { error.Text = "Enter the code first."; return; }
            var form = await Form(code.Text); Window.Sheet("New mail settings", form);
        }, "main"));
        try { info.Text = $"We sent a code to {(await Api.Post<CodesInfo>("codes/change")).SentTo}. A recovery code works too."; }
        catch (UserError e) { info.Text = "You can enter a recovery code instead of an emailed code."; error.Text = e.Message; }
    }

    static async Task<Control> Form(string? currentCode)
    {
        // An email alert that already works is a good start.
        var known = currentCode is null ? (await Api.Get<List<Notifier>>("notifiers")).FirstOrDefault(n => n.Kind == "email") : (await Api.Get<CodesInfo>("codes")).Mail;
        var read = new Dictionary<string, Func<string>>(); var fields = Col(14);
        foreach (var f in Schema.Notifiers.First(k => k.Kind == "email").Fields.Where(f => Shown.Contains(f.Key)))
        {
            var value = known?.Get(f.Key) ?? ""; Control input;
            if (f.Options != null) { var c = Pick(f.Options.Select(o => new Choice(o, Catalog.Word(o))), value); read[f.Key] = c.Value; input = c; }
            else { var t = Text(value, "", f.Type == "password"); read[f.Key] = () => t.Text ?? ""; input = t; }
            fields.Children.Add(Field(f.Key == "to" ? "Send codes to" : f.Label, input, f.Key == "to" ? "Your own mailbox. Separate several addresses with commas" : f.Hint));
        }
        var error = T("", "bad");
        fields.Children.Add(error);
        fields.Children.Add(Row(8, Btn("Send a code to this address", async () =>
        {
            error.Text = "";
            var mail = new Notifier { Id = currentCode is null ? known?.Id ?? "" : "", Kind = "email", Name = "Email codes", Settings = read.ToDictionary(r => r.Key, r => r.Value()) };
            try { await Api.Post("codes/setup", new { mail, currentCode }); }
            catch (UserError e) { error.Text = e.Message; return; }
            Enter(mail.Get("to"));
        }, "main")));
        return currentCode is null ? SettingsPage.Section("Set up", "Enter the mail server that sends the codes, and your mailbox. Your mail provider lists these settings.", fields) : fields;
    }

    static void Enter(string to)
    {
        var code = Text("", "Six digits"); var error = T("", "bad");
        Window.Sheet("Check your email", Col(18, T($"We sent a code to {to}. Enter it to turn on email codes.", "dim"), Field("Code", code), error), Btn("Cancel", Window.CloseSheet), Btn("Confirm", async () =>
        {
            List<string> recovery;
            try { recovery = (await Api.Post<JsonElement>("codes/confirm", new { value = code.Text })).GetProperty("recovery").Deserialize<List<string>>()!; }
            catch (UserError e) { error.Text = e.Message; return; }
            var all = string.Join(Environment.NewLine, recovery);
            Window.Sheet("Save your recovery codes", Col(16, T("Print these or keep them in a password manager, not on this computer. Each works once instead of an emailed code, for example when your mail server is down. They are not shown again."), Card(new SelectableTextBlock { Text = all, FontSize = 15, LineHeight = 26 }, 16)),
                Btn("Copy", async () => { if (Window.Clipboard is { } c) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(c, all); Window.Say("Copied."); }), Btn("I saved them", async () => { Window.CloseSheet(); await Window.Refresh(); }, "main"));
        }, "main"));
    }
}
