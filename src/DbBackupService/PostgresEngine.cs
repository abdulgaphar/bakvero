using Npgsql;

namespace DbBackup;

/// <summary>
/// The dump method backs up single databases with pg_dump. The physical method backs up the whole server with pg_basebackup,
/// which can also take incremental backups from PostgreSQL 17 on.
/// </summary>
public class PostgresEngine : IEngine
{
    public const string Cluster = "(whole server)";
    static bool Physical(Connection c) => c.Get("method", "dump") == "physical";
    static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
    static string L(string s) => "'" + s.Replace("'", "''") + "'";

    static async Task<NpgsqlConnection> Open(Connection c, CancellationToken ct, string db = "postgres")
    {
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = c.Require("host"), Port = c.Int("port", 5432), Username = c.Require("user"), Password = c.Get("password"), Database = db,
            Timeout = 15, CommandTimeout = 0, Pooling = false,
            SslMode = c.Get("ssl", "prefer") switch { "require" => SslMode.Require, "disable" => SslMode.Disable, _ => SslMode.Prefer },
        };
        var sql = new NpgsqlConnection(b.ToString());
        try { await sql.OpenAsync(ct); return sql; }
        catch { await sql.DisposeAsync(); throw; }
    }
    static async Task<List<string[]>> Rows(NpgsqlConnection sql, string text, CancellationToken ct, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(text, sql);
        foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<string[]>();
        while (await r.ReadAsync(ct)) rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i))!).ToArray());
        return rows;
    }
    static async Task Exec(NpgsqlConnection sql, string text, CancellationToken ct) { await using var cmd = new NpgsqlCommand(text, sql); await cmd.ExecuteNonQueryAsync(ct); }
    static async Task<bool> Exists(NpgsqlConnection sql, string db, CancellationToken ct) => (await Rows(sql, "SELECT 1 FROM pg_database WHERE datname=$1", ct, db)).Count > 0;

    static Dictionary<string, string> Env(Connection c) => new()
    {
        ["PGHOST"] = c.Require("host"), ["PGPORT"] = c.Int("port", 5432).ToString(), ["PGUSER"] = c.Require("user"),
        ["PGPASSWORD"] = c.Get("password"), ["PGSSLMODE"] = c.Get("ssl", "prefer"), ["PGCONNECT_TIMEOUT"] = "15",
    };
    static string Exe(Connection c, string name) => Tool.Find(c.Get("toolsPath"), name, "postgresql");

    public BackupType[] Types(Connection c) => Physical(c) ? [BackupType.Full, BackupType.Incremental] : [BackupType.Full];
    public async Task Test(Connection c, CancellationToken ct) { await using var sql = await Open(c, ct); await Rows(sql, "SELECT 1", ct); }
    public async Task<List<string>> ListDatabases(Connection c, CancellationToken ct)
    {
        if (Physical(c)) return [Cluster];
        await using var sql = await Open(c, ct);
        return (await Rows(sql, "SELECT datname FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY datname", ct)).Select(r => r[0]).ToList();
    }

    public async Task<EngineResult> Backup(BackupContext x)
    {
        if (Physical(x.Connection)) return await BackupPhysical(x);
        if (x.Requested != BackupType.Full) throw new UserError("Incremental PostgreSQL backups need the physical method and PostgreSQL 17 or later.");
        await using var sql = await Open(x.Connection, x.Ct);
        var info = (await Rows(sql, "SELECT pg_encoding_to_char(encoding), datcollate, datctype FROM pg_database WHERE datname=$1", x.Ct, x.Database)).FirstOrDefault()
            ?? throw new UserError($"The database {x.Database} does not exist on this server.");
        var file = Path.Combine(x.WorkDir, Tool.SafeName(x.Database) + ".dump");
        var env = Env(x.Connection); env["PGDATABASE"] = x.Database;
        await Tool.Run(Exe(x.Connection, "pg_dump"), ["--format=custom", "--no-password", "--file=" + file], x.Ct, env);
        // Reading the table of contents back proves that the archive is complete enough to open.
        await Tool.Run(Exe(x.Connection, "pg_restore"), ["--list", file], x.Ct);
        return new(BackupType.Full, file, new() { ["file"] = Path.GetFileName(file), ["encoding"] = info[0], ["collate"] = info[1], ["ctype"] = info[2] });
    }

    static string ManifestPath(string dataDir, string backupId) => Path.Combine(dataDir, "manifests", backupId + ".manifest");

    /// <summary>Removes the local manifest of an expired backup. Only physical PostgreSQL backups have one.</summary>
    public static void ForgetManifest(string dataDir, string backupId)
    { if (File.Exists(ManifestPath(dataDir, backupId))) File.Delete(ManifestPath(dataDir, backupId)); }

    async Task<EngineResult> BackupPhysical(BackupContext x)
    {
        await using var sql = await Open(x.Connection, x.Ct);
        int version = int.Parse((await Rows(sql, "SELECT current_setting('server_version_num')", x.Ct))[0][0]) / 10000;
        var system = (await Rows(sql, "SELECT system_identifier::text FROM pg_control_system()", x.Ct))[0][0];
        var folder = Path.Combine(x.WorkDir, "data");
        var args = new List<string> { "--pgdata=" + folder, "--format=plain", "--wal-method=stream", "--checkpoint=fast", "--no-password" };
        var type = x.Requested; string? manifest = null;
        if (type == BackupType.Incremental)
        {
            if (version < 17) throw new UserError($"This server runs PostgreSQL {version}. Incremental backups need PostgreSQL 17 or later.");
            if ((await Rows(sql, "SHOW summarize_wal", x.Ct))[0][0] != "on") throw new UserError("Incremental PostgreSQL backups need summarize_wal = on in postgresql.conf.");
            if (x.Chain.Count > 0) manifest = ManifestPath(x.DataDir, x.Chain[^1].Id);
            if (manifest is null || !File.Exists(manifest) || x.Chain[0].Meta.GetValueOrDefault("systemId") != system)
            { x.Log("No usable earlier backup exists, so this run takes a full backup."); type = BackupType.Full; }
            else args.Add("--incremental=" + manifest);
        }
        else if (type != BackupType.Full) throw new UserError("PostgreSQL supports full and incremental backups.");
        await Tool.Run(Exe(x.Connection, "pg_basebackup"), args, x.Ct, Env(x.Connection));
        Directory.CreateDirectory(Path.Combine(x.DataDir, "manifests"));
        File.Copy(Path.Combine(folder, "backup_manifest"), ManifestPath(x.DataDir, x.BackupId), true);
        var meta = new Dictionary<string, string> { ["method"] = "physical", ["systemId"] = system, ["serverVersion"] = version.ToString() };
        if (type == BackupType.Incremental) meta["parent"] = x.Chain[^1].Id;
        return new(type, folder, meta);
    }

    public async Task CheckTarget(Connection c, string database, RestoreRequest r, CancellationToken ct)
    {
        if (database == Cluster)
        {
            if (string.IsNullOrWhiteSpace(r.TargetPath) || !Path.IsPathFullyQualified(r.TargetPath)) throw new UserError("Enter the full path of an empty folder for the restored PostgreSQL data directory.");
            if (Directory.Exists(r.TargetPath) && Directory.EnumerateFileSystemEntries(r.TargetPath).Any()) throw new UserError("The target folder is not empty. A PostgreSQL data directory is only restored into an empty folder.");
            return;
        }
        await using var sql = await Open(c, ct);
        if (await Exists(sql, database, ct) && !r.Overwrite) throw new UserError($"The database {database} already exists. Choose another name, or allow overwriting.");
        if (database is "postgres" or "template0" or "template1") throw new UserError($"{database} is a PostgreSQL system database and cannot be a restore target.");
    }

    public async Task Restore(RestoreContext x)
    {
        var meta = x.Pieces[0].Record.Meta;
        if (meta.GetValueOrDefault("method") == "physical")
        {
            // pg_combinebackup also accepts a single full backup, and checks the manifests on the way.
            await Tool.Run(Exe(x.Connection, "pg_combinebackup"), ["--output=" + x.Request.TargetPath, .. x.Pieces.Select(p => p.Folder)], x.Ct);
            x.Log($"The data directory is ready in {x.Request.TargetPath}. Start PostgreSQL {meta["serverVersion"]} on it to use it.");
            return;
        }
        await using var sql = await Open(x.Connection, x.Ct);
        // Restore under a temporary name and swap at the end, so a failed restore leaves the existing database alone.
        var temp = $"restore_{Store.NewId()}";
        await Exec(sql, $"CREATE DATABASE {Q(temp)} TEMPLATE template0 ENCODING {L(meta["encoding"])} LC_COLLATE {L(meta["collate"])} LC_CTYPE {L(meta["ctype"])}", x.Ct);
        try
        {
            var env = Env(x.Connection); env["PGDATABASE"] = temp;
            var args = new List<string> { "--exit-on-error", "--no-password", "--dbname=" + temp };
            if (x.Request.IgnoreOwners) args.AddRange(["--no-owner", "--no-privileges"]);
            await Tool.Run(Exe(x.Connection, "pg_restore"), [.. args, Path.Combine(x.Pieces[0].Folder, meta["file"])], x.Ct, env);
            if (await Exists(sql, x.TargetDatabase, x.Ct)) await Exec(sql, $"DROP DATABASE {Q(x.TargetDatabase)} WITH (FORCE)", x.Ct);
            await Exec(sql, $"ALTER DATABASE {Q(temp)} RENAME TO {Q(x.TargetDatabase)}", x.Ct);
        }
        catch { await Exec(sql, $"DROP DATABASE IF EXISTS {Q(temp)} WITH (FORCE)", CancellationToken.None); throw; }
    }
}
