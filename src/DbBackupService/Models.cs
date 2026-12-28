using System.Text.Json;
using System.Text.Json.Serialization;

namespace DbBackup;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
}

/// <summary>Full is strongest. When several schedules fire together, the strongest one runs.</summary>
public enum BackupType { Log, Incremental, Differential, Full }
public enum RunStatus { Running, Success, Partial, Failed, Skipped }

/// <summary>A configured item whose fields are described by <see cref="Schema"/>.</summary>
public class ConfigItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public Dictionary<string, string> Settings { get; set; } = new();

    public string Get(string key, string fallback = "") =>
        Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;
    public string Require(string key) =>
        Get(key) is { Length: > 0 } v ? v : throw new UserError($"{Name}: the setting \"{key}\" is empty.");
    public bool Flag(string key) => Get(key).Equals("true", StringComparison.OrdinalIgnoreCase);
    public int Int(string key, int fallback) => int.TryParse(Get(key), out var v) ? v : fallback;
}

public class Connection : ConfigItem { public bool Monitor { get; set; } }
public class Destination : ConfigItem { }
public class Notifier : ConfigItem
{
    public bool OnSuccess { get; set; }
    public bool OnFailure { get; set; } = true;
    public bool OnDowntime { get; set; } = true;
}

public class Schedule { public string Cron { get; set; } = ""; public BackupType Type { get; set; } = BackupType.Full; }
public class JobDestination
{
    public string DestinationId { get; set; } = "";
    /// <summary>0 means no limit. A backup is removed once either limit expires it.</summary>
    public int KeepDays { get; set; }
    /// <summary>Number of full backups, each with its dependants, to keep per database. 0 means no limit.</summary>
    public int KeepFulls { get; set; }
}
public class LogShipping
{
    public string ConnectionId { get; set; } = "";
    /// <summary>Suffix added to the database name on the standby server. Empty keeps the same name.</summary>
    public string Suffix { get; set; } = "";
    /// <summary>True leaves the standby readable between restores.</summary>
    public bool Standby { get; set; }
}

public class Job
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string ConnectionId { get; set; } = "";
    /// <summary>Database names. "*" means every user database at run time.</summary>
    public List<string> Databases { get; set; } = new();
    public List<string> Paths { get; set; } = new();
    public List<string> Excludes { get; set; } = new();
    public List<Schedule> Schedules { get; set; } = new();
    public List<JobDestination> Destinations { get; set; } = new();
    public List<string> NotifierIds { get; set; } = new();
    public string EncryptionPassword { get; set; } = "";
    public bool RunMissed { get; set; } = true;
    public LogShipping? LogShipping { get; set; }
}

public class Run
{
    public string Id { get; set; } = "";
    public string JobId { get; set; } = "";
    public string JobName { get; set; } = "";
    public string Action { get; set; } = "backup";
    public string Trigger { get; set; } = "";
    public BackupType Type { get; set; }
    public RunStatus Status { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public string Error { get; set; } = "";
    public string Log { get; set; } = "";
}

/// <summary>One stored backup file. ChainId is the id of the full backup it depends on.</summary>
public class BackupRecord
{
    public string Id { get; set; } = "";
    public string RunId { get; set; } = "";
    public string JobId { get; set; } = "";
    public string JobName { get; set; } = "";
    public string ConnectionId { get; set; } = "";
    public string Engine { get; set; } = "";
    public string Database { get; set; } = "";
    public BackupType Type { get; set; }
    public string ChainId { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string FileName { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    [JsonIgnore] public string EncryptionPassword { get; set; } = "";
    public bool Encrypted { get; set; }
    public Dictionary<string, string> Meta { get; set; } = new();
    public List<string> CopyDestinationIds { get; set; } = new();
}

public class AppSettings
{
    public string TempFolder { get; set; } = "";
    public string HeartbeatUrl { get; set; } = "";
    public string SupportEmail { get; set; } = "";
    public int HistoryDays { get; set; } = 365;
    public string UpdateManifestUrl { get; set; } = "";
    public string UpdatePublicKeyPem { get; set; } = "";
    public bool AutoUpdate { get; set; }
    /// <summary>Allows signing in from a browser on this computer. The desktop app does not need it.</summary>
    public bool WebAccess { get; set; }
}

public class RestoreRequest
{
    public string? ConnectionId { get; set; }
    public string? TargetDatabase { get; set; }
    public bool Overwrite { get; set; }
    /// <summary>Folder to restore into, for file backups and PostgreSQL physical backups.</summary>
    public string? TargetPath { get; set; }
    /// <summary>Stop replay at this database-server local time. Applies to log and MySQL incremental backups.</summary>
    public DateTime? StopAt { get; set; }
    /// <summary>PostgreSQL only: do not restore original owners and grants.</summary>
    public bool IgnoreOwners { get; set; }
    /// <summary>The emailed one-time code, or a recovery code.</summary>
    public string? Code { get; set; }
    [JsonIgnore] public string ApprovedBy { get; set; } = "";
}

/// <summary>An error whose message is meant for the person reading it.</summary>
public class UserError(string message) : Exception(message);

/// <summary>What the overview screen shows.</summary>
public class Overview
{
    public List<JobStatus> Jobs { get; set; } = new();
    public List<ServerStatus> Servers { get; set; } = new();
    public int Databases { get; set; }
    public int Backups { get; set; }
    public long StoredBytes { get; set; }
    public Dictionary<string, long> BytesByDestination { get; set; } = new();
}
public class JobStatus
{
    public Job Job { get; set; } = new();
    public DateTime? NextUtc { get; set; }
    public Run? Last { get; set; }
    /// <summary>Worst result per day, oldest first, ending today. Null means nothing ran.</summary>
    public List<RunStatus?> Days { get; set; } = new();
}
public class ServerStatus { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Kind { get; set; } = ""; public bool Monitored { get; set; } public DateTime? DownSinceUtc { get; set; } }
