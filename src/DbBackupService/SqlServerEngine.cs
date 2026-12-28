using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Dac;

namespace DbBackup;

public class SqlServerEngine : IEngine
{
    static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    static string ConnectionString(Connection c, string db = "master")
    {
        var b = new SqlConnectionStringBuilder
        {
            DataSource = c.Require("server"), InitialCatalog = db, ApplicationName = "DbBackupService", ConnectTimeout = 15,
            Encrypt = SqlConnectionEncryptOption.Mandatory, TrustServerCertificate = c.Flag("trustCertificate"), Pooling = false,
        };
        if (c.Get("auth", "sql") == "windows") b.IntegratedSecurity = true;
        else { b.UserID = c.Require("user"); b.Password = c.Get("password"); }
        return b.ToString();
    }
    static async Task<SqlConnection> Open(Connection c, CancellationToken ct, string db = "master")
    {
        var sql = new SqlConnection(ConnectionString(c, db));
        try { await sql.OpenAsync(ct); return sql; }
        catch { await sql.DisposeAsync(); throw; }
    }
    static SqlCommand Cmd(SqlConnection sql, string text, params (string, object)[] args)
    {
        var cmd = new SqlCommand(text, sql) { CommandTimeout = 0 };
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        return cmd;
    }
    static async Task Exec(SqlConnection sql, string text, CancellationToken ct, params (string, object)[] args)
    { await using var cmd = Cmd(sql, text, args); await cmd.ExecuteNonQueryAsync(ct); }
    static async Task<T?> Scalar<T>(SqlConnection sql, string text, CancellationToken ct, params (string, object)[] args)
    { await using var cmd = Cmd(sql, text, args); var v = await cmd.ExecuteScalarAsync(ct); return v is null or DBNull ? default : (T)Convert.ChangeType(v, typeof(T), CultureInfo.InvariantCulture); }
    static async Task<List<Dictionary<string, object>>> Rows(SqlConnection sql, string text, CancellationToken ct, params (string, object)[] args)
    {
        await using var cmd = Cmd(sql, text, args); await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, object>>();
        while (await r.ReadAsync(ct)) rows.Add(Enumerable.Range(0, r.FieldCount).ToDictionary(r.GetName, r.GetValue, StringComparer.OrdinalIgnoreCase));
        return rows;
    }

    static bool Native(Connection c) => c.Get("method", "native") == "native";
    public BackupType[] Types(Connection c) => Native(c) ? [BackupType.Full, BackupType.Differential, BackupType.Log] : [BackupType.Full];

    public async Task Test(Connection c, CancellationToken ct) { await using var sql = await Open(c, ct); await Scalar<int>(sql, "SELECT 1", ct); }

    public async Task<List<string>> ListDatabases(Connection c, CancellationToken ct)
    {
        await using var sql = await Open(c, ct);
        return (await Rows(sql, "SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0 AND is_in_standby = 0 AND name NOT IN ('rdsadmin','distribution') ORDER BY name", ct))
            .Select(r => (string)r["name"]).ToList();
    }

    /// <summary>The folder SQL Server writes to, and the path at which this service reaches the same folder.</summary>
    static async Task<(string Server, string Local)> Folders(Connection c, SqlConnection sql, CancellationToken ct)
    {
        var server = c.Get("serverBackupDir");
        if (server == "") server = await Scalar<string>(sql, "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000))", ct) ?? "";
        if (server == "") throw new UserError("SQL Server reports no default backup folder. Set the backup folder on the connection.");
        var local = c.Get("accessPath", server);
        if (!Directory.Exists(local))
            throw new UserError($"This service cannot open {local}. For a remote SQL Server, share its backup folder and set \"Same folder as this service sees it\", or use the bacpac method.");
        return (server, local);
    }
    static string Join(string dir, string file) => dir.TrimEnd('/', '\\') + (dir.Contains('\\') || !dir.StartsWith('/') ? "\\" : "/") + file;

    public async Task<EngineResult> Backup(BackupContext x)
    {
        if (!Native(x.Connection)) return await BackupBacpac(x);
        await using var sql = await Open(x.Connection, x.Ct);
        var info = (await Rows(sql, "SELECT recovery_model_desc AS model, state_desc AS state FROM sys.databases WHERE name=@db", x.Ct, ("@db", x.Database))).FirstOrDefault()
            ?? throw new UserError($"The database {x.Database} does not exist on this server.");
        if ((string)info["state"] != "ONLINE") throw new UserError($"The database {x.Database} is {info["state"]}, so it cannot be backed up.");
        var type = x.Requested;
        if (type == BackupType.Incremental) throw new UserError("SQL Server uses differential and transaction log backups, not incremental ones.");
        if (type == BackupType.Log && (string)info["model"] == "SIMPLE")
            throw new UserError($"{x.Database} uses the SIMPLE recovery model, which has no log backups. Switch it to FULL, or schedule differential backups.");
        if (type == BackupType.Differential && x.Database.Equals("master", StringComparison.OrdinalIgnoreCase)) type = BackupType.Full;
        if (type != BackupType.Full && x.Chain.Count == 0) { x.Log("No usable full backup exists yet, so this run takes a full backup."); type = BackupType.Full; }

        var (file, meta) = await Take(type);
        if (type != BackupType.Full && !Continues(type, meta, x.Chain, out var why))
        {
            x.Log($"{why} Taking a full backup to start a new chain.");
            File.Delete(file);
            (file, meta) = await Take(type = BackupType.Full);
        }
        return new(type, file, meta);

        async Task<(string, Dictionary<string, string>)> Take(BackupType t)
        {
            var (server, local) = await Folders(x.Connection, sql, x.Ct);
            var name = $"dbbackup_{x.BackupId}_{t}.bak".ToLowerInvariant();
            var serverFile = Join(server, name); var localFile = Path.Combine(local, name);
            try
            {
                var what = t == BackupType.Log ? "LOG" : "DATABASE";
                var options = t == BackupType.Differential ? "DIFFERENTIAL, " : "";
                await Exec(sql, $"BACKUP {what} {Q(x.Database)} TO DISK=@f WITH {options}CHECKSUM, FORMAT, INIT", x.Ct, ("@f", serverFile));
                await Exec(sql, "RESTORE VERIFYONLY FROM DISK=@f WITH CHECKSUM", x.Ct, ("@f", serverFile));
                var h = (await Rows(sql, "RESTORE HEADERONLY FROM DISK=@f", x.Ct, ("@f", serverFile)))[0];
                if (!File.Exists(localFile)) throw new UserError($"SQL Server wrote the backup, but this service cannot see it in {local}. Check that both folder settings point to the same folder.");
                var target = Path.Combine(x.WorkDir, Tool.SafeName(x.Database) + ".bak");
                await using (var output = File.Create(target)) await Tool.CopyInto(localFile, output, x.Ct);
                string S(string k) => Convert.ToString(h[k], CultureInfo.InvariantCulture) ?? "";
                return (target, new()
                {
                    ["firstLsn"] = S("FirstLSN"), ["lastLsn"] = S("LastLSN"), ["setGuid"] = S("BackupSetGUID"),
                    ["baseGuid"] = S("DifferentialBaseGUID"), ["file"] = Path.GetFileName(target), ["serverVersion"] = S("SoftwareVersionMajor"),
                });
            }
            finally { TryDelete(localFile, x.Log); }
        }
    }

    static bool Continues(BackupType type, Dictionary<string, string> meta, List<BackupRecord> chain, out string why)
    {
        why = "";
        if (type == BackupType.Differential)
        {
            if (meta["baseGuid"] == chain[0].Meta["setGuid"]) return true;
            why = "Another tool or job took a full backup since ours, so this differential would not match.";
            return false;
        }
        var last = chain.Where(b => b.Type is BackupType.Log or BackupType.Full).Max(b => Engines.Lsn(b, "lastLsn"));
        if (decimal.Parse(meta["firstLsn"], CultureInfo.InvariantCulture) <= last && decimal.Parse(meta["lastLsn"], CultureInfo.InvariantCulture) >= last) return true;
        why = "The transaction log chain has a gap, for example because another tool backed up the log.";
        return false;
    }

    static void TryDelete(string path, Action<string> log)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"Could not delete the temporary file {path}: {e.Message}"); }
    }

    async Task<EngineResult> BackupBacpac(BackupContext x)
    {
        if (x.Requested != BackupType.Full) throw new UserError("The bacpac method only supports full backups. Use native backups for differential and log backups.");
        var file = Path.Combine(x.WorkDir, Tool.SafeName(x.Database) + ".bacpac");
        await Task.Run(() => new DacServices(ConnectionString(x.Connection, x.Database)).ExportBacpac(file, x.Database, cancellationToken: x.Ct), x.Ct);
        return new(BackupType.Full, file, new() { ["file"] = Path.GetFileName(file), ["method"] = "bacpac" });
    }

    static async Task<bool> Exists(SqlConnection sql, string db, CancellationToken ct) =>
        await Scalar<int>(sql, "SELECT COUNT(*) FROM sys.databases WHERE name=@db", ct, ("@db", db)) > 0;

    public async Task CheckTarget(Connection c, string database, RestoreRequest r, CancellationToken ct)
    {
        await using var sql = await Open(c, ct);
        if (await Exists(sql, database, ct) && !r.Overwrite) throw new UserError($"The database {database} already exists. Choose another name, or allow overwriting.");
    }

    public async Task Restore(RestoreContext x)
    {
        await using var sql = await Open(x.Connection, x.Ct);
        if (x.Pieces[0].Record.Meta.GetValueOrDefault("method") == "bacpac") { await RestoreBacpac(x, sql); return; }
        bool exists = await Exists(sql, x.TargetDatabase, x.Ct);
        if (exists) await Exec(sql, $"IF DATABASEPROPERTYEX(@db,'Status')='ONLINE' ALTER DATABASE {Q(x.TargetDatabase)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", x.Ct, ("@db", x.TargetDatabase));
        try
        {
            foreach (var piece in x.Pieces)
            {
                x.Log($"Restoring {piece.Record.Type.ToString().ToLowerInvariant()} backup from {piece.Record.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");
                await RestorePiece(sql, x.Connection, x.TargetDatabase, piece, "NORECOVERY",
                    piece == x.Pieces[^1] && piece.Record.Type == BackupType.Log ? x.Request.StopAt : null, x.Log, x.Ct);
            }
            await Exec(sql, $"RESTORE DATABASE {Q(x.TargetDatabase)} WITH RECOVERY", x.Ct);
        }
        finally
        {
            if (exists) await Exec(sql, $"IF DATABASEPROPERTYEX(@db,'Status')='ONLINE' ALTER DATABASE {Q(x.TargetDatabase)} SET MULTI_USER", CancellationToken.None, ("@db", x.TargetDatabase));
        }
    }

    static async Task RestorePiece(SqlConnection sql, Connection c, string db, RestorePiece piece, string finish, DateTime? stopAt, Action<string> log, CancellationToken ct)
    {
        var (server, local) = await Folders(c, sql, ct);
        var name = $"dbbackup_restore_{Store.NewId()}.bak";
        var localFile = Path.Combine(local, name); var serverFile = Join(server, name);
        try
        {
            File.Copy(Path.Combine(piece.Folder, piece.Record.Meta["file"]), localFile);
            var args = new List<(string, object)> { ("@f", serverFile) };
            var with = finish + ", CHECKSUM";
            if (piece.Record.Type == BackupType.Full)
            {
                var data = await Scalar<string>(sql, "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000))", ct);
                var logs = await Scalar<string>(sql, "SELECT CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000))", ct);
                int i = 0;
                foreach (var f in await Rows(sql, "RESTORE FILELISTONLY FROM DISK=@f", ct, ("@f", serverFile)))
                {
                    var kind = (string)f["Type"];
                    var ext = kind == "L" ? ".ldf" : kind == "D" ? (i == 0 ? ".mdf" : ".ndf") : "";
                    args.Add(($"@l{i}", (string)f["LogicalName"]));
                    args.Add(($"@p{i}", Join((kind == "L" ? logs : data)!, $"{Tool.SafeName(db)}_{i}{ext}")));
                    with += $", MOVE @l{i} TO @p{i}";
                    i++;
                }
                with += ", REPLACE";
            }
            if (stopAt != null) { with += ", STOPAT=@stop"; args.Add(("@stop", stopAt.Value.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture))); }
            await Exec(sql, $"RESTORE {(piece.Record.Type == BackupType.Log ? "LOG" : "DATABASE")} {Q(db)} FROM DISK=@f WITH {with}", ct, args.ToArray());
        }
        finally { TryDelete(localFile, log); }
    }

    async Task RestoreBacpac(RestoreContext x, SqlConnection sql)
    {
        var file = Path.Combine(x.Pieces[0].Folder, x.Pieces[0].Record.Meta["file"]);
        bool exists = await Exists(sql, x.TargetDatabase, x.Ct);
        // An existing database is replaced only after the import has succeeded under a temporary name.
        var name = exists ? $"{x.TargetDatabase}_restore_{Store.NewId()[..6]}" : x.TargetDatabase;
        using (var package = BacPackage.Load(file))
            await Task.Run(() => new DacServices(ConnectionString(x.Connection)).ImportBacpac(package, name, x.Ct), x.Ct);
        if (!exists) return;
        x.Log("Import finished. Replacing the existing database.");
        await Exec(sql, $"DROP DATABASE {Q(x.TargetDatabase)}", x.Ct);
        await Exec(sql, $"ALTER DATABASE {Q(name)} MODIFY NAME = {Q(x.TargetDatabase)}", x.Ct);
    }

    /// <summary>Applies backups to a log shipping standby and leaves it ready for the next log.</summary>
    public async Task ApplyToStandby(Connection c, string db, List<RestorePiece> pieces, bool readable, Action<string> log, CancellationToken ct)
    {
        await using var sql = await Open(c, ct);
        var (server, _) = await Folders(c, sql, ct);
        if (await Exists(sql, db, ct))
        {
            var state = await Rows(sql, "SELECT is_in_standby AS s, state_desc AS d FROM sys.databases WHERE name=@db", ct, ("@db", db));
            bool standby = (bool)state[0]["s"];
            if (!standby && (string)state[0]["d"] == "ONLINE")
                throw new UserError($"{db} on the standby server is a normal online database. Log shipping will not overwrite it. Delete it or choose another suffix.");
            if (standby) await Exec(sql, $"ALTER DATABASE {Q(db)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ct);
        }
        foreach (var piece in pieces)
        {
            bool last = piece == pieces[^1];
            var finish = last && readable ? $"STANDBY=N'{Join(server, $"dbbackup_{Tool.SafeName(db)}_undo.dat").Replace("'", "''")}'" : "NORECOVERY";
            await RestorePiece(sql, c, db, piece, finish, null, log, ct);
        }
        if (readable) await Exec(sql, $"IF DATABASEPROPERTYEX(@db,'UserAccess')='SINGLE_USER' ALTER DATABASE {Q(db)} SET MULTI_USER", ct, ("@db", db));
    }
}
