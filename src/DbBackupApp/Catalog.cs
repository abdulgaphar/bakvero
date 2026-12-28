namespace DbBackup.App;

/// <summary>Something the user can add. Several entries can share one kind with different starting values.</summary>
public record Offer(string Title, string Blurb, string Kind, string Icon, string Color, string Group = "", Dictionary<string, string>? Preset = null, string[]? Hide = null, string Tools = "");

public static class Catalog
{
    static Dictionary<string, string> P(params string[] kv) => Enumerable.Range(0, kv.Length / 2).ToDictionary(i => kv[i * 2], i => kv[i * 2 + 1]);
    static readonly string[] Shared = ["method", "serverBackupDir", "accessPath"];

    public static readonly Offer[] Connections =
    [
        new("SQL Server", "Full, differential and transaction log backups", "sqlserver", "database", "#B5452C", "Databases", P("method", "native", "auth", "sql")),
        new("Azure SQL", "Full backups of cloud databases", "sqlserver", "cloud", "#1769AA", "Databases", P("method", "bacpac", "auth", "sql"), [.. Shared, "auth"]),
        new("RDS for SQL Server", "Amazon cloud, full backups", "sqlserver", "cloud", "#B8651B", "Databases", P("method", "bacpac", "auth", "sql", "trustCertificate", "true"), [.. Shared, "auth"]),
        new("MySQL or MariaDB", "Full and incremental backups", "mysql", "database", "#226A8C", "Databases", P("port", "3306"), Tools: "mysql"),
        new("RDS for MySQL", "Amazon cloud, full and incremental", "mysql", "cloud", "#B8651B", "Databases", P("port", "3306", "ssl", "required"), Tools: "mysql"),
        new("PostgreSQL databases", "Full backups, one file per database", "postgresql", "database", "#3C5A96", "Databases", P("port", "5432", "method", "dump"), ["method"], "postgresql"),
        new("PostgreSQL server", "Whole server, full and incremental (version 17+)", "postgresql", "server", "#3C5A96", "Databases", P("port", "5432", "method", "physical"), ["method"], "postgresql"),
        new("Files and folders", "Any file this computer can read", "files", "folder", "#7A6A1F", "Files"),
    ];
    public static readonly Offer[] Destinations =
    [
        new("Local folder", "A disk in this computer", "folder", "folder", "#0E6F5C", "This computer and network", null, ["user", "password"]),
        new("Network folder", "A Windows share", "folder", "network", "#0E6F5C", "This computer and network", P("path", @"\\")),
        new("NAS", "Synology, QNAP and others, by share", "folder", "server", "#0E6F5C", "This computer and network", P("path", @"\\")),
        new("FTP", "Without encryption", "ftp", "transfer", "#5A6470", "File servers", P("security", "none", "port", "21"), ["security", "fingerprint"]),
        new("FTPS", "FTP with TLS encryption", "ftp", "transfer", "#1E7F54", "File servers", P("security", "explicit", "port", "21")),
        new("SFTP", "Over SSH, password or key", "sftp", "lock", "#1E7F54", "File servers", P("port", "22")),
        new("OneDrive Personal", "Microsoft account", "onedrive", "cloud", "#1769AA", "Cloud storage"),
        new("OneDrive Business", "Work or school account", "onedrivebusiness", "cloud", "#1769AA", "Cloud storage"),
        new("Google Drive", "Google account", "googledrive", "cloud", "#2C7D43", "Cloud storage"),
        new("Dropbox", "Dropbox account", "dropbox", "cloud", "#2455C3", "Cloud storage"),
        new("Box", "Box account", "box", "cloud", "#1F5FA8", "Cloud storage"),
        new("Yandex.Disk", "Yandex account", "yandex", "cloud", "#B93A2E", "Cloud storage"),
        new("Amazon S3", "Bucket in any AWS region", "s3", "bucket", "#B8651B", "Cloud storage", P("region", "us-east-1")),
        new("S3-compatible", "MinIO, Wasabi, Cloudflare R2 and others", "s3compatible", "bucket", "#5A6470", "Cloud storage", P("region", "us-east-1")),
        new("Azure Storage", "Blob container", "azure", "bucket", "#1769AA", "Cloud storage"),
        new("Backblaze B2", "Bucket with an application key", "b2", "bucket", "#B93A2E", "Cloud storage"),
    ];
    public static readonly Offer[] Notifiers =
    [
        new("Email", "Through your own mail server", "email", "mail", "#0E6F5C", "Channels"),
        new("Slack", "Message in a channel", "slack", "chat", "#6B3A78", "Channels"),
        new("Microsoft Teams", "Card in a channel", "teams", "chat", "#4B53A8", "Channels"),
        new("Discord", "Message in a channel", "discord", "chat", "#4A58C9", "Channels"),
        new("Webhook", "Signed JSON to your own system", "webhook", "hook", "#5A6470", "Channels"),
    ];

    /// <summary>Finds the entry that best describes a saved item.</summary>
    public static Offer For(ConfigItem i) => i.Kind switch
    {
        "sqlserver" when i.Get("method") == "bacpac" && i.Get("server").Contains("rds.amazonaws.com") => Connections[2],
        "sqlserver" when i.Get("method") == "bacpac" && i.Get("server").Contains("database.windows.net") => Connections[1],
        "sqlserver" => Connections[0],
        "mysql" => Connections[i.Get("host").Contains("rds.amazonaws.com") ? 4 : 3],
        "postgresql" => Connections[i.Get("method") == "physical" ? 6 : 5],
        "folder" => Destinations[i.Get("path").StartsWith(@"\\") ? 1 : 0],
        "ftp" => Destinations[i.Get("security") == "none" ? 3 : 4],
        _ => Connections.Concat(Destinations).Concat(Notifiers).First(o => o.Kind == i.Kind),
    };

    public static BackupType[] Types(Connection c) => c.Kind switch
    {
        "sqlserver" when c.Get("method", "native") == "native" => [BackupType.Full, BackupType.Differential, BackupType.Log],
        "mysql" => [BackupType.Full, BackupType.Incremental],
        "postgresql" when c.Get("method") == "physical" => [BackupType.Full, BackupType.Incremental],
        _ => [BackupType.Full],
    };

    /// <summary>Words for the values that settings store.</summary>
    public static string Word(string v) => v switch
    {
        "sql" => "SQL Server login", "windows" => "Windows account of the service", "native" => "Native backup (full, differential, log)", "bacpac" => "Export file (full only)",
        "preferred" or "prefer" => "Use when available", "required" or "require" => "Always", "disabled" or "disable" => "Never", "explicit" => "Explicit TLS", "implicit" => "Implicit TLS",
        "none" => "None", "starttls" => "STARTTLS", "ssl" => "SSL/TLS", "dump" => "One file per database", "physical" => "Whole server", _ => v,
    };
}

/// <summary>Turns cron expressions into friendly choices and back.</summary>
public record Frequency(string Mode, int Every, int Hour, int Minute, int Day, string Cron)
{
    static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    public static Choice[] Modes => [new("minutes", "Every few minutes"), new("hours", "Every few hours"), new("daily", "Every day"), new("weekly", "Every week"), new("monthly", "Every month"), new("cron", "Cron expression")];
    public static IEnumerable<Choice> WeekDays => Days.Select((d, i) => new Choice(i.ToString(), d));

    public static Frequency Parse(string cron)
    {
        var f = new Frequency("cron", 15, 2, 0, 0, cron); var p = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 5) return f;
        bool m = int.TryParse(p[0], out var minute), h = int.TryParse(p[1], out var hour), any = p[3] == "*";
        if (!any) return f;
        if (p[0].StartsWith("*/") && int.TryParse(p[0][2..], out var n) && p[1] == "*" && p[2] == "*" && p[4] == "*") return f with { Mode = "minutes", Every = n };
        if (m && (p[1] == "*" || p[1].StartsWith("*/")) && p[2] == "*" && p[4] == "*") return f with { Mode = "hours", Every = p[1] == "*" ? 1 : int.Parse(p[1][2..]), Minute = minute };
        if (!m || !h) return f;
        f = f with { Hour = hour, Minute = minute };
        if (p[2] == "*" && p[4] == "*") return f with { Mode = "daily" };
        if (p[2] == "*" && int.TryParse(p[4], out var w)) return f with { Mode = "weekly", Day = w % 7 };
        if (p[4] == "*" && int.TryParse(p[2], out var d)) return f with { Mode = "monthly", Day = d };
        return f;
    }
    public string ToCron() => Mode switch
    {
        "minutes" => $"*/{Every} * * * *", "hours" => Every == 1 ? $"{Minute} * * * *" : $"{Minute} */{Every} * * *", "daily" => $"{Minute} {Hour} * * *",
        "weekly" => $"{Minute} {Hour} * * {Day}", "monthly" => $"{Minute} {Hour} {Day} * *", _ => Cron,
    };
    public static string Describe(string cron)
    {
        var f = Parse(cron); var at = new TimeOnly(f.Hour, f.Minute).ToString("t");
        return f.Mode switch
        {
            "minutes" => $"every {f.Every} minutes", "hours" => f.Every == 1 ? "every hour" : $"every {f.Every} hours", "daily" => $"daily at {at}",
            "weekly" => $"{Days[f.Day]}s at {at}", "monthly" => $"monthly on day {f.Day} at {at}", _ => cron,
        };
    }
}
