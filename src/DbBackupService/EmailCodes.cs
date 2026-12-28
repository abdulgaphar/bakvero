using System.Security.Cryptography;
using System.Text;

namespace DbBackup;

/// <summary>Where one-time codes go, with the hashes of the unused recovery codes.</summary>
public class CodeSettings
{
    public Notifier Mail { get; set; } = new();
    public List<string> RecoveryHashes { get; set; } = new();
}

/// <summary>
/// One-time codes by email. A code belongs to one action, works once, and stops after ten minutes or five wrong tries.
/// Recovery codes replace an emailed code when the mail server cannot be reached.
/// </summary>
public class EmailCodes(Store store)
{
    record Pending(string Code, DateTime Expires) { public int Wrong; }
    readonly Dictionary<string, Pending> _pending = new();
    readonly Queue<DateTime> _sent = new();
    (Notifier Mail, string Subject)? _setup;
    const int Minutes = 10, MaxWrong = 5, MaxSent = 30;
    public const string NotSet = "Set up email codes in the desktop app first, under Email codes.";

    public CodeSettings? Settings => store.Find<CodeSettings>("main");
    public CodeSettings Required => Settings ?? throw new UserError(NotSet);
    static string Hash(string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
    static string Clean(string? code) => new((code ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>Shows which mailbox to open without giving the address away.</summary>
    public string Hint => string.Join(", ", (Settings?.Mail.Get("to") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(a => a.IndexOf('@') is > 0 and var at ? a[..1] + "***" + a[at..] : "***"));

    public Task Send(string subject, string what, CancellationToken ct) => Send(Required.Mail, subject, what, ct);

    async Task Send(Notifier mail, string subject, string what, CancellationToken ct)
    {
        var now = DateTime.UtcNow; var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
        lock (_pending)
        {
            while (_sent.TryPeek(out var t) && t < now.AddMinutes(-15)) _sent.Dequeue();
            if (_sent.Count >= MaxSent) throw new UserError("Too many codes were sent. Wait 15 minutes, or use a recovery code.");
            _sent.Enqueue(now);
            foreach (var old in _pending.Where(p => p.Value.Expires < now).Select(p => p.Key).ToList()) _pending.Remove(old);
            _pending[subject] = new(code, now.AddMinutes(Minutes));
        }
        try
        {
            await Notifications.Send(mail, new(NoticeKind.Success, $"Bakvero code: {code}",
                $"{code} is your code to {what}.\n\nComputer: {Environment.MachineName}\nIt works once, for {Minutes} minutes. If you did not ask for it, do not share it, and check who can use this computer."), ct);
        }
        catch (Exception e) when (e is not (OperationCanceledException or UserError)) { throw new UserError("The code could not be sent: " + e.Message); }
    }

    /// <summary>Uses up a code. Returns how it was approved, for the log, and a way to give the code back when the action could not start.</summary>
    public (string How, Action GiveBack) Use(string subject, string? entered)
    {
        var code = Clean(entered);
        lock (_pending)
        {
            if (code.Length == 16 && Settings is { } s && s.RecoveryHashes.Remove(Hash(code)))
            {
                store.Save("main", s);
                return ("a recovery code", () => { lock (_pending) if (Settings is { } now) { now.RecoveryHashes.Add(Hash(code)); store.Save("main", now); } });
            }
            if (!_pending.TryGetValue(subject, out var p) || p.Expires < DateTime.UtcNow) throw new UserError("Enter the code from the email. If you have none, or it is older than ten minutes, ask for a new one.");
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.Code), Encoding.UTF8.GetBytes(code)))
            {
                if (++p.Wrong >= MaxWrong) { _pending.Remove(subject); throw new UserError("Too many wrong codes. Ask for a new one."); }
                throw new UserError("That code is wrong.");
            }
            _pending.Remove(subject);
            return ("an emailed code", () => { lock (_pending) _pending.TryAdd(subject, p); });
        }
    }

    /// <summary>Sends a code to a new address. Once codes are set up, only somebody with a valid code can change the address.</summary>
    public async Task StartSetup(Notifier mail, string? currentCode, CancellationToken ct)
    {
        mail.Kind = "email"; mail.Name = "Email codes";
        var current = Settings; var source = string.IsNullOrEmpty(mail.Id) ? current?.Mail : store.Find<Notifier>(mail.Id);
        Schema.Merge(mail, source);
        if (mail.Settings.ContainsValue(Schema.Mask)) throw new UserError("Enter the mail password again.");
        foreach (var key in new[] { "host", "from", "to" }) mail.Require(key);
        var undo = current is null ? null : Use("change", currentCode).GiveBack;
        var subject = "setup:" + Store.NewId();
        try { await Send(mail, subject, "confirm this address for backup codes", ct); }
        catch { undo?.Invoke(); throw; }
        lock (_pending) _setup = (mail, subject);
    }

    /// <summary>Saves the new address and returns fresh recovery codes, which are shown once.</summary>
    public List<string> FinishSetup(string? code)
    {
        (Notifier Mail, string Subject) setup; lock (_pending) setup = _setup ?? throw new UserError("Send a code to the address first.");
        // A recovery code proves nothing about the new address.
        if (Clean(code).Length != 6) throw new UserError("Enter the six digits from the email.");
        Use(setup.Subject, code);
        const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var codes = Enumerable.Range(0, 8).Select(_ => string.Join("-", Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetString(letters, 4)))).ToList();
        lock (_pending) { store.Save("main", new CodeSettings { Mail = setup.Mail, RecoveryHashes = codes.Select(c => Hash(Clean(c))).ToList() }); _setup = null; }
        return codes;
    }
}
