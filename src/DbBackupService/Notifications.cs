using System.Security.Cryptography;
using System.Text;
using MailKit.Security;
using MimeKit;

namespace DbBackup;

public enum NoticeKind { Success, Failure, Down, Up }
public record Notice(NoticeKind Kind, string Title, string Body, object? Data = null);

public static class Notifications
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    static bool Wants(Notifier n, NoticeKind k) => k switch
    { NoticeKind.Success => n.OnSuccess, NoticeKind.Failure => n.OnFailure, _ => n.OnDowntime };

    /// <summary>Sends to every notifier that wants this notice. Returns the errors, because one broken channel must not stop the others.</summary>
    public static async Task<List<string>> SendAll(IEnumerable<Notifier> notifiers, Notice notice, CancellationToken ct)
    {
        var errors = new List<string>();
        await Task.WhenAll(notifiers.Where(n => Wants(n, notice.Kind)).Select(async n =>
        {
            for (int attempt = 1; ; attempt++)
                try { await Send(n, notice, ct); return; }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (attempt < 3) { await Task.Delay(attempt * 2000, ct); continue; }
                    lock (errors) errors.Add($"Notification \"{n.Name}\" failed: {e.Message}");
                    return;
                }
        }));
        return errors;
    }

    public static async Task Send(Notifier n, Notice x, CancellationToken ct)
    {
        if (n.Kind == "email") { await Email(n, x, ct); return; }
        var url = n.Require("url");
        var text = $"{x.Title}\n{x.Body}".Trim();
        object payload = n.Kind switch
        {
            "slack" => new { text = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;") },
            "discord" => new { content = text.Length > 1900 ? text[..1900] + "…" : text, allowed_mentions = new { parse = Array.Empty<string>() } },
            "teams" => new
            {
                type = "message",
                attachments = new[] { new { contentType = "application/vnd.microsoft.card.adaptive", content = new {
                    type = "AdaptiveCard", version = "1.4", body = new object[] {
                        new { type = "TextBlock", text = x.Title, weight = "Bolder", wrap = true }, new { type = "TextBlock", text = x.Body, wrap = true } } } } },
            },
            "webhook" => new { @event = x.Kind.ToString().ToLowerInvariant(), title = x.Title, message = x.Body, time = DateTime.UtcNow, data = x.Data },
            _ => throw new UserError($"Unknown notification type \"{n.Kind}\"."),
        };
        var body = Json.Write(payload);
        using var r = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (n.Kind == "webhook" && n.Get("secret") is { Length: > 0 } secret)
            r.Headers.Add("X-Signature-256", "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant());
        using var answer = await Http.SendAsync(r, ct);
        if (!answer.IsSuccessStatusCode) throw new IOException($"the service answered {(int)answer.StatusCode}.");
    }

    static async Task Email(Notifier n, Notice x, CancellationToken ct)
    {
        var m = new MimeMessage { Subject = x.Title.ReplaceLineEndings(" ") };
        m.From.Add(MailboxAddress.Parse(n.Require("from")));
        m.To.AddRange(InternetAddressList.Parse(n.Require("to")));
        m.Body = new TextPart("plain") { Text = x.Body };
        using var c = new MailKit.Net.Smtp.SmtpClient { Timeout = 30_000 };
        var security = n.Get("security", "starttls") switch { "ssl" => SecureSocketOptions.SslOnConnect, "none" => SecureSocketOptions.None, _ => SecureSocketOptions.StartTls };
        await c.ConnectAsync(n.Require("host"), n.Int("port", 587), security, ct);
        if (n.Get("user") != "") await c.AuthenticateAsync(n.Get("user"), n.Get("password"), ct);
        await c.SendAsync(new MailKit.SendRequest(m), ct);
        await c.DisconnectAsync(true, ct);
    }
}
