using Microsoft.Data.Sqlite;

namespace DbBackup;

/// <summary>SQLite storage for configuration (encrypted at rest) and history.</summary>
public class Store
{
    readonly string _cs;
    readonly Protector _protector;
    public string DataDir { get; }

    public Store(string dataDir)
    {
        DataDir = dataDir;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dataDir);
        else Directory.CreateDirectory(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _protector = new Protector(dataDir);
        _cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataDir, "service.db"), DefaultTimeout = 30 }.ToString();
        Exec("PRAGMA journal_mode=WAL");
        Exec("""
            CREATE TABLE IF NOT EXISTS items(kind TEXT, id TEXT, data BLOB, PRIMARY KEY(kind, id));
            CREATE TABLE IF NOT EXISTS runs(id TEXT PRIMARY KEY, job TEXT, started TEXT, status TEXT, data TEXT);
            CREATE INDEX IF NOT EXISTS runs_started ON runs(started);
            CREATE TABLE IF NOT EXISTS backups(id TEXT PRIMARY KEY, job TEXT, db TEXT, chain TEXT, created TEXT, data TEXT, secret BLOB);
            CREATE INDEX IF NOT EXISTS backups_job ON backups(job, db, created);
            CREATE TABLE IF NOT EXISTS copies(backup TEXT, destination TEXT, PRIMARY KEY(backup, destination));
            CREATE TABLE IF NOT EXISTS state(key TEXT PRIMARY KEY, value TEXT);
            """);
    }

    public static string NewId() => Guid.NewGuid().ToString("N")[..16];
    static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    SqliteConnection Open() { var c = new SqliteConnection(_cs); c.Open(); return c; }
    static SqliteCommand Cmd(SqliteConnection c, string sql, object?[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + (i + 1), args[i] ?? DBNull.Value);
        return cmd;
    }
    int Exec(string sql, params object?[] args) { using var c = Open(); using var cmd = Cmd(c, sql, args); return cmd.ExecuteNonQuery(); }
    List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        using var c = Open(); using var cmd = Cmd(c, sql, args); using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    // Configuration
    static string KindOf<T>() => typeof(T).Name.ToLowerInvariant();
    public List<T> All<T>() => Query("SELECT data FROM items WHERE kind=$1", r => Json.Read<T>(_protector.Unprotect((byte[])r[0])), KindOf<T>());
    public T? Find<T>(string id) where T : class =>
        Query("SELECT data FROM items WHERE kind=$1 AND id=$2", r => Json.Read<T>(_protector.Unprotect((byte[])r[0])), KindOf<T>(), id).FirstOrDefault();
    public T Get<T>(string id) where T : class => Find<T>(id) ?? throw new UserError($"The {KindOf<T>()} was not found. It may have been deleted.");
    public void Save<T>(string id, T item) =>
        Exec("INSERT INTO items VALUES($1,$2,$3) ON CONFLICT(kind,id) DO UPDATE SET data=excluded.data", KindOf<T>(), id, _protector.Protect(Json.Write(item)));
    public void Remove<T>(string id) => Exec("DELETE FROM items WHERE kind=$1 AND id=$2", KindOf<T>(), id);
    public AppSettings Settings => Find<AppSettings>("main") ?? new AppSettings();

    // Small values
    public string? GetState(string key) => Query("SELECT value FROM state WHERE key=$1", r => r.GetString(0), key).FirstOrDefault();
    public void SetState(string key, string? value)
    {
        if (value is null) Exec("DELETE FROM state WHERE key=$1", key);
        else Exec("INSERT INTO state VALUES($1,$2) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);
    }
    public DateTime? GetTime(string key) => GetState(key) is { } v
        ? DateTime.Parse(v, null, System.Globalization.DateTimeStyles.RoundtripKind) : null;
    public void SetTime(string key, DateTime utc) => SetState(key, utc.ToString("O"));

    // Runs
    public void SaveRun(Run run) =>
        Exec("INSERT INTO runs VALUES($1,$2,$3,$4,$5) ON CONFLICT(id) DO UPDATE SET status=excluded.status, data=excluded.data",
            run.Id, run.JobId, Stamp(run.StartedUtc), run.Status.ToString(), Json.Write(run));
    public Run? FindRun(string id) => Query("SELECT data FROM runs WHERE id=$1", r => Json.Read<Run>(r.GetString(0)), id).FirstOrDefault();
    public List<Run> Runs(string? jobId, int limit, string? status = null, DateTime? fromUtc = null, DateTime? toUtc = null) =>
        Query("SELECT data FROM runs WHERE ($1 IS NULL OR job=$1) AND ($3 IS NULL OR status=$3) AND ($4 IS NULL OR started>=$4) AND ($5 IS NULL OR started<$5) ORDER BY started DESC LIMIT $2",
            r => Json.Read<Run>(r.GetString(0)), jobId, limit, status, fromUtc is { } f ? Stamp(f) : null, toUtc is { } u ? Stamp(u) : null);
    public void PruneRuns(DateTime beforeUtc) => Exec("DELETE FROM runs WHERE started < $1 AND status <> 'Running'", Stamp(beforeUtc));

    // Backups
    BackupRecord ReadBackup(SqliteDataReader r)
    {
        var b = Json.Read<BackupRecord>(r.GetString(0));
        if (r[1] is byte[] secret) b.EncryptionPassword = _protector.Unprotect(secret);
        b.CopyDestinationIds = r.IsDBNull(2) ? [] : r.GetString(2).Split(',').ToList();
        return b;
    }
    const string BackupSelect = "SELECT data, secret, (SELECT group_concat(destination) FROM copies WHERE backup=backups.id) FROM backups ";

    /// <summary>Records a backup and its copies together, so a backup is never listed without a place to restore it from.</summary>
    public void AddBackup(BackupRecord b)
    {
        using var c = Open(); using var tx = c.BeginTransaction();
        using (var cmd = Cmd(c, "INSERT INTO backups VALUES($1,$2,$3,$4,$5,$6,$7)",
            [b.Id, b.JobId, b.Database, b.ChainId, Stamp(b.CreatedUtc), Json.Write(b), b.Encrypted ? _protector.Protect(b.EncryptionPassword) : null]))
        { cmd.Transaction = tx; cmd.ExecuteNonQuery(); }
        foreach (var d in b.CopyDestinationIds)
        {
            using var cmd = Cmd(c, "INSERT INTO copies VALUES($1,$2)", [b.Id, d]);
            cmd.Transaction = tx; cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
    public BackupRecord? FindBackup(string id) => Query(BackupSelect + "WHERE id=$1", ReadBackup, id).FirstOrDefault();
    public List<BackupRecord> Backups(string? jobId = null, string? db = null, int limit = -1) =>
        Query(BackupSelect + "WHERE ($1 IS NULL OR job=$1) AND ($2 IS NULL OR db=$2) ORDER BY created DESC, rowid DESC LIMIT $3", ReadBackup, jobId, db, limit);
    /// <summary>Backups of one chain, oldest first.</summary>
    public List<BackupRecord> Chain(string chainId) => Query(BackupSelect + "WHERE chain=$1 ORDER BY created, rowid", ReadBackup, chainId);
    public void RemoveCopy(string backupId, string destinationId)
    {
        Exec("DELETE FROM copies WHERE backup=$1 AND destination=$2", backupId, destinationId);
        Exec("DELETE FROM backups WHERE id=$1 AND NOT EXISTS(SELECT 1 FROM copies WHERE backup=$1)", backupId);
    }
}
