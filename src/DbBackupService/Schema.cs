namespace DbBackup;

public record Field(string Key, string Label, string Type = "text", string Hint = "", string[]? Options = null);
public record KindInfo(string Kind, string Label, Field[] Fields, bool OAuth = false);

/// <summary>Describes every connection, destination and notifier. The web console builds its forms from this.</summary>
public static class Schema
{
    public const string Mask = "********";

    static Field T(string k, string l, string hint = "") => new(k, l, "text", hint);
    static Field P(string k, string l, string hint = "") => new(k, l, "password", hint);
    static Field B(string k, string l, string hint = "") => new(k, l, "checkbox", hint);
    static Field S(string k, string l, string hint, params string[] o) => new(k, l, "select", hint, o);

    public static readonly KindInfo[] Connections =
    [
        new("sqlserver", "SQL Server / Azure SQL / Amazon RDS",
        [
            T("server", "Server", "host, host\\instance or host,port"),
            S("auth", "Sign-in", "windows uses the service account", "sql", "windows"),
            T("user", "User"), P("password", "Password"),
            B("trustCertificate", "Trust the server certificate", "For self-signed certificates"),
            S("method", "Method", "Use bacpac for Azure SQL, Amazon RDS, or a remote server with no shared folder (full backups only)", "native", "bacpac"),
            T("serverBackupDir", "Backup folder on the SQL Server", "As the SQL Server sees it. Empty uses its default backup folder"),
            T("accessPath", "Same folder as this service sees it", "Needed for a remote server, for example \\\\sql01\\backup"),
        ]),
        new("mysql", "MySQL",
        [
            T("host", "Host"), T("port", "Port", "3306"), T("user", "User"), P("password", "Password"),
            S("ssl", "TLS", "", "preferred", "required", "disabled"),
            T("toolsPath", "MySQL bin folder", "Folder with mysqldump, mysql and mysqlbinlog. Empty uses PATH"),
        ]),
        new("postgresql", "PostgreSQL",
        [
            T("host", "Host"), T("port", "Port", "5432"), T("user", "User"), P("password", "Password"),
            S("ssl", "TLS", "", "prefer", "require", "disable"),
            S("method", "Method", "physical backs up the whole server and allows incremental backups (PostgreSQL 17 or later)", "dump", "physical"),
            T("toolsPath", "PostgreSQL bin folder", "Folder with pg_dump, pg_restore and pg_basebackup. Empty uses PATH"),
        ]),
        new("files", "Files and folders", []),
    ];

    static readonly Field[] OAuthFields =
    [
        T("clientId", "App client ID", "From the app you register with the provider"),
        P("clientSecret", "App client secret"),
        T("folder", "Folder", "For example Backups"),
    ];
    static readonly Field[] S3Fields =
    [
        T("bucket", "Bucket"), T("region", "Region", "For example us-east-1"),
        T("accessKey", "Access key"), P("secretKey", "Secret key"), T("folder", "Folder"),
    ];

    public static readonly KindInfo[] Destinations =
    [
        new("folder", "Local folder, network folder or NAS",
        [
            T("path", "Folder", "D:\\Backups or \\\\nas\\backups"),
            T("user", "Network user", "Only for a share that needs its own sign-in"), P("password", "Network password"),
        ]),
        new("ftp", "FTP / FTPS",
        [
            T("host", "Host"), T("port", "Port", "21, or 990 for implicit"), T("user", "User"), P("password", "Password"),
            S("security", "Security", "none sends the password in clear text", "explicit", "implicit", "none"),
            T("fingerprint", "Certificate SHA-256 fingerprint", "Only for a self-signed certificate"),
            T("folder", "Folder"),
        ]),
        new("sftp", "SFTP",
        [
            T("host", "Host"), T("port", "Port", "22"), T("user", "User"), P("password", "Password"),
            new("privateKey", "Private key", "secretarea", "OpenSSH or PEM text"), P("passphrase", "Key passphrase"),
            T("fingerprint", "Host key SHA-256 fingerprint", "Pinned on first use when empty"),
            T("folder", "Folder"),
        ]),
        new("s3", "Amazon S3", S3Fields),
        new("s3compatible", "S3-compatible storage", [T("endpoint", "Endpoint URL"), .. S3Fields]),
        new("b2", "Backblaze B2", S3Fields),
        new("azure", "Azure Storage",
            [P("connectionString", "Connection string"), T("container", "Container"), T("folder", "Folder")]),
        new("onedrive", "OneDrive Personal", OAuthFields, true),
        new("onedrivebusiness", "OneDrive Business", OAuthFields, true),
        new("googledrive", "Google Drive", OAuthFields, true),
        new("dropbox", "Dropbox", OAuthFields, true),
        new("box", "Box", OAuthFields, true),
        new("yandex", "Yandex.Disk", OAuthFields, true),
    ];

    public static readonly KindInfo[] Notifiers =
    [
        new("email", "Email (SMTP)",
        [
            T("host", "SMTP server"), T("port", "Port", "587"),
            S("security", "Security", "", "starttls", "ssl", "none"),
            T("user", "User"), P("password", "Password"), T("from", "From"), T("to", "To", "Separate addresses with commas"),
        ]),
        new("slack", "Slack", [P("url", "Incoming webhook URL")]),
        new("teams", "Microsoft Teams", [P("url", "Workflow webhook URL")]),
        new("discord", "Discord", [P("url", "Webhook URL")]),
        new("webhook", "Custom webhook",
            [P("url", "URL"), P("secret", "Signing secret", "Optional. Adds an X-Signature-256 header (HMAC-SHA256 of the body)")]),
    ];

    static bool IsSecret(Field f) => f.Type is "password" or "secretarea";
    static KindInfo Find(ConfigItem item) =>
        Connections.Concat(Destinations).Concat(Notifiers).FirstOrDefault(k => k.Kind == item.Kind)
        ?? throw new UserError($"Unknown type \"{item.Kind}\".");

    /// <summary>Hides secrets, plus internal values such as OAuth tokens, before an item leaves the service.</summary>
    public static T Masked<T>(T item) where T : ConfigItem
    {
        var copy = Json.Read<T>(Json.Write(item));
        var info = Find(item);
        var known = info.Fields.Select(f => f.Key).ToHashSet();
        if (info.OAuth) copy.Settings["connected"] = item.Get("refreshToken") != "" ? "true" : "false";
        foreach (var key in copy.Settings.Keys.Where(k => !known.Contains(k) && k != "connected").ToList()) copy.Settings.Remove(key);
        foreach (var f in info.Fields.Where(IsSecret))
            if (copy.Get(f.Key) != "") copy.Settings[f.Key] = Mask;
        return copy;
    }

    /// <summary>Validates an incoming item and keeps stored secrets where the caller sent the mask back.</summary>
    public static void Merge(ConfigItem incoming, ConfigItem? stored)
    {
        if (string.IsNullOrWhiteSpace(incoming.Name)) throw new UserError("Enter a name.");
        var info = Find(incoming);
        var known = info.Fields.ToDictionary(f => f.Key);
        foreach (var key in incoming.Settings.Keys.Where(k => !known.ContainsKey(k)).ToList()) incoming.Settings.Remove(key);
        if (stored is null || stored.Kind != incoming.Kind) return;
        // A stored secret must not be silently sent to a different server.
        string[] targets = ["server", "host", "endpoint"];
        bool moved = targets.Any(t => stored.Get(t) != incoming.Get(t));
        foreach (var f in info.Fields.Where(IsSecret))
            if (incoming.Get(f.Key) == Mask)
            {
                if (moved) throw new UserError($"Enter \"{f.Label}\" again, because the server address changed.");
                incoming.Settings[f.Key] = stored.Get(f.Key);
            }
        if (info.OAuth && stored.Get("clientId") == incoming.Get("clientId"))
            foreach (var key in new[] { "refreshToken", "accessToken", "expires" })
                if (stored.Get(key) != "") incoming.Settings[key] = stored.Get(key);
    }
}
