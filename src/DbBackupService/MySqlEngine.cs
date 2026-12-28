using System.Text.RegularExpressions;
using MySqlConnector;

namespace DbBackup;

/// <summary>Full backups use mysqldump in one transaction. Incremental backups copy the binary logs written since the previous backup.</summary>
public class MySqlEngine : IEngine
{
    static readonly HashSet<string> SystemDbs = new(StringComparer.OrdinalIgnoreCase) { "mysql", "information_schema", "performance_schema", "sys" };
    static string Q(string s) => "`" + s.Replace("`", "``") + "`";

    static async Task<MySqlConnection> Open(Connection c, CancellationToken ct)
    {
        var b = new MySqlConnectionStringBuilder
        {
            Server = c.Require("host"), Port = (uint)c.Int("port", 3306), UserID = c.Require("user"), Password = c.Get("password"),
            ConnectionTimeout = 15, DefaultCommandTimeout = 0, Pooling = false, AllowPublicKeyRetrieval = c.Get("ssl", "preferred") == "disabled",
            SslMode = c.Get("ssl", "preferred") switch { "required" => MySqlSslMode.Required, "disabled" => MySqlSslMode.Disabled, _ => MySqlSslMode.Preferred },
        };
        try { return await Connect(); }
        catch (MySqlException e) when (b.SslMode == MySqlSslMode.Preferred && e.Message.StartsWith("SSL Authentication Error"))
        {
            // Old servers offer TLS versions that current systems refuse. "Preferred" allows continuing without TLS, "required" does not.
            b.SslMode = MySqlSslMode.Disabled;
            return await Connect();
        }

        async Task<MySqlConnection> Connect()
        {
            var sql = new MySqlConnection(b.ToString());
            try { await sql.OpenAsync(ct); return sql; }
            catch { await sql.DisposeAsync(); throw; }
        }
    }
    static async Task<List<string>> Column(MySqlConnection sql, string text, CancellationToken ct, params (string, object)[] args)
    {
        await using var cmd = new MySqlCommand(text, sql);
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<string>();
        while (await r.ReadAsync(ct)) list.Add(r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0))!);
        return list;
    }
    static async Task Exec(MySqlConnection sql, string text, CancellationToken ct) { await using var cmd = new MySqlCommand(text, sql); await cmd.ExecuteNonQueryAsync(ct); }

    public BackupType[] Types(Connection c) => [BackupType.Full, BackupType.Incremental];
    public async Task Test(Connection c, CancellationToken ct) { await using var sql = await Open(c, ct); await Column(sql, "SELECT 1", ct); }
    public async Task<List<string>> ListDatabases(Connection c, CancellationToken ct)
    {
        await using var sql = await Open(c, ct);
        return (await Column(sql, "SHOW DATABASES", ct)).Where(d => !SystemDbs.Contains(d)).ToList();
    }

    /// <summary>A command line tool plus the options this particular version knows. MySQL versions and MariaDB differ a lot.</summary>
    sealed record Client(string Exe, bool Maria, HashSet<string> Options)
    {
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Client> Known = new();
        public bool Has(string option) => Options.Contains(option);
        public static async Task<Client> Find(Connection c, string name, CancellationToken ct)
        {
            var exe = Tool.Find(c.Get("toolsPath"), name, "mysql");
            var key = exe + (File.Exists(exe) ? File.GetLastWriteTimeUtc(exe).Ticks : 0);
            if (Known.TryGetValue(key, out var known)) return known;
            var version = await Tool.Run(exe, ["--version"], ct);
            var help = await Tool.Run(exe, ["--no-defaults", "--help"], ct);
            var options = Regex.Matches(help, @"^\s{2}(?:-\S, )?--([a-z0-9-]+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToHashSet();
            return Known[key] = new(exe, version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase), options);
        }

        /// <summary>
        /// "Preferred" is what every client does when nothing is set, and MySQL 5.6 rejects the word itself, so it is never sent.
        /// "Required" must be enforced or refused, never dropped.
        /// </summary>
        public string TlsLines(string mode)
        {
            const string noVerify = "skip-ssl-verify-server-cert\n"; // MariaDB 11.4+ otherwise rejects self-signed certificates.
            var verify = Maria && Has("ssl-verify-server-cert") ? noVerify : "";
            return mode switch
            {
                "required" when Has("ssl-mode") => "ssl-mode=REQUIRED\n",
                "required" when Maria && Has("ssl") => "ssl\n" + verify,
                "required" => throw new UserError($"{Path.GetFileName(Exe)} is too old to guarantee an encrypted connection. Use newer MySQL client tools, or set TLS to preferred."),
                "disabled" when Has("ssl") => "skip-ssl\n",
                "disabled" when Has("ssl-mode") => "ssl-mode=DISABLED\n",
                "disabled" => "",
                _ => verify,
            };
        }

        /// <summary>Credentials go in a private option file, so they never show up in the process list.</summary>
        public string OptionFile(Connection c, string workDir)
        {
            static string Esc(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "").Replace("\r", "") + "\"";
            var path = Path.Combine(workDir, Path.GetFileNameWithoutExtension(Exe) + ".cnf");
            File.WriteAllText(path, $"[client]\nhost={Esc(c.Require("host"))}\nport={c.Int("port", 3306)}\nprotocol=tcp\nuser={Esc(c.Require("user"))}\npassword={Esc(c.Get("password"))}\n" + TlsLines(c.Get("ssl", "preferred")));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return "--defaults-extra-file=" + path;
        }
    }

    /// <summary>Identifies the server, so binary logs of one server never continue a backup of another.</summary>
    static async Task<string> ServerId(MySqlConnection sql, CancellationToken ct) =>
        (await Column(sql, "SHOW VARIABLES LIKE 'server_uuid'", ct)).Count > 0
            ? (await Column(sql, "SELECT @@server_uuid", ct))[0]
            : (await Column(sql, "SELECT CONCAT(@@server_id, '@', @@hostname, ':', @@port)", ct))[0]; // MariaDB has no server_uuid.

    public async Task<EngineResult> Backup(BackupContext x)
    {
        await using var sql = await Open(x.Connection, x.Ct);
        if ((await Column(sql, "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@d", x.Ct, ("@d", x.Database))).Count == 0)
            throw new UserError($"The database {x.Database} does not exist on this server.");
        bool binlog = (await Column(sql, "SELECT @@log_bin", x.Ct))[0] is "1" or "True";
        if (x.Requested == BackupType.Incremental)
        {
            if (!binlog) throw new UserError("Incremental MySQL backups need binary logging. Turn on log_bin on the server.");
            if ((await Column(sql, "SELECT @@binlog_format", x.Ct))[0] != "ROW") throw new UserError("Incremental MySQL backups need binlog_format=ROW on the server.");
            if (x.Chain.Count == 0) x.Log("No usable full backup exists yet, so this run takes a full backup.");
            else if (await Incremental(x, sql) is { } result) return result;
        }
        else if (x.Requested != BackupType.Full) throw new UserError("MySQL supports full and incremental backups.");
        // Recording the log position needs extra rights. Without them, a job that only takes full backups still works.
        bool position = binlog && (x.Requested == BackupType.Incremental || x.Job.Schedules.Any(s => s.Type == BackupType.Incremental)
            || (await Column(sql, "SHOW GRANTS", x.Ct)).Any(g => g.Contains(" ON *.* ") && (g.Contains("ALL PRIVILEGES") || g.Contains("RELOAD") && g.Contains("REPLICATION CLIENT"))));
        return await Full(x, sql, position);
    }

    static async Task<EngineResult> Full(BackupContext x, MySqlConnection sql, bool binlog)
    {
        var file = Path.Combine(x.WorkDir, Tool.SafeName(x.Database) + ".sql");
        var dump = await Client.Find(x.Connection, "mysqldump", x.Ct);
        var args = new List<string> { dump.OptionFile(x.Connection, x.WorkDir), "--single-transaction", "--quick", "--routines", "--triggers", "--events", "--hex-blob", "--default-character-set=utf8mb4" };
        if (dump.Has("no-tablespaces")) args.Add("--no-tablespaces");
        if (binlog) args.Add(dump.Has("source-data") ? "--source-data=2" : "--master-data=2"); // Renamed in MySQL 8.0.26.
        if (dump.Has("set-gtid-purged")) args.Add("--set-gtid-purged=OFF");
        if (dump.Has("column-statistics")) args.Add("--column-statistics=0"); // MySQL 8 clients ask older servers for a table they lack.
        args.AddRange(["--result-file=" + file, "--", x.Database]);
        await Tool.Run(dump.Exe, args, x.Ct);
        // mysqldump writes this line last, so its absence means a cut-off dump.
        if (!Tail(file).Contains("-- Dump completed")) throw new UserError("mysqldump did not finish writing the dump.");
        var meta = new Dictionary<string, string> { ["file"] = Path.GetFileName(file) };
        if (binlog)
        {
            var head = string.Join('\n', File.ReadLines(file).Take(60));
            var m = Regex.Match(head, @"(?:MASTER|SOURCE)_LOG_FILE='([^']+)',\s*(?:MASTER|SOURCE)_LOG_POS=(\d+)");
            if (m.Success) { meta["binlogFile"] = m.Groups[1].Value; meta["binlogPos"] = m.Groups[2].Value; }
        }
        meta["serverUuid"] = await ServerId(sql, x.Ct);
        meta["charset"] = (await Column(sql, "SELECT DEFAULT_CHARACTER_SET_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@d", x.Ct, ("@d", x.Database)))[0];
        meta["collation"] = (await Column(sql, "SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@d", x.Ct, ("@d", x.Database)))[0];
        return new(BackupType.Full, file, meta);
    }

    static string Tail(string file)
    {
        using var f = File.OpenRead(file);
        f.Seek(-Math.Min(f.Length, 400), SeekOrigin.End);
        return new StreamReader(f).ReadToEnd();
    }

    /// <summary>Returns null when the logs cannot continue the chain, in which case a full backup is taken.</summary>
    static async Task<EngineResult?> Incremental(BackupContext x, MySqlConnection sql)
    {
        var parent = x.Chain[^1];
        var first = parent.Meta.GetValueOrDefault("binlogFile", ""); var pos = parent.Meta.GetValueOrDefault("binlogPos", "");
        if (first == "" || await ServerId(sql, x.Ct) != x.Chain[0].Meta.GetValueOrDefault("serverUuid"))
        { x.Log("The last backup does not match this server's binary logs. Taking a full backup."); return null; }
        await Exec(sql, "FLUSH BINARY LOGS", x.Ct);
        var logs = await Column(sql, "SHOW BINARY LOGS", x.Ct);
        int from = logs.IndexOf(first);
        if (from < 0) { x.Log($"The server has already removed the binary log {first}. Taking a full backup. Increase binlog_expire_logs_seconds to avoid this."); return null; }
        var wanted = logs.Skip(from).Take(logs.Count - from - 1).ToList();
        var folder = Path.Combine(x.WorkDir, "binlogs");
        Directory.CreateDirectory(folder);
        var reader = await Client.Find(x.Connection, "mysqlbinlog", x.Ct);
        await Tool.Run(reader.Exe,
            [reader.OptionFile(x.Connection, x.WorkDir), "--read-from-remote-server", "--raw", "--result-file=" + folder + Path.DirectorySeparatorChar, .. wanted], x.Ct);
        var files = wanted.Select(w => Path.Combine(folder, w)).ToList();
        if (files.FirstOrDefault(f => !File.Exists(f)) is { } missing) throw new UserError($"mysqlbinlog did not download {Path.GetFileName(missing)}.");
        if (await Unsafe(x, files, pos) is { } statement)
        {
            x.Log("The binary logs hold a statement that cannot be replayed for this database alone, so this run takes a full backup. Statement: " + statement);
            return null;
        }
        return new(BackupType.Incremental, folder, new()
        {
            ["startFile"] = first, ["startPos"] = pos, ["files"] = string.Join(',', wanted), ["binlogFile"] = logs[^1], ["binlogPos"] = "4", ["parent"] = parent.Id,
        });
    }

    /// <summary>
    /// mysqlbinlog filters schema changes by the session's current database, not by the table named in the statement.
    /// A change to our database made from elsewhere would be lost, and a change to another database made from ours would be
    /// replayed there. This finds either case.
    /// </summary>
    static async Task<string?> Unsafe(BackupContext x, List<string> files, string pos)
    {
        var reader = await Client.Find(x.Connection, "mysqlbinlog", x.Ct);
        async Task<List<string>> Decode(string name, params string[] extra)
        {
            var output = Path.Combine(x.WorkDir, name);
            await Tool.Run(reader.Exe, ["--no-defaults", "--base64-output=DECODE-ROWS", "--start-position=" + pos, .. extra, .. files], x.Ct, stdoutFile: output);
            var list = Statements(output).ToList();
            File.Delete(output);
            return list;
        }
        var all = await Decode("all.sql");
        var ours = await Decode("ours.sql", "--database=" + x.Database);
        var mine = Mentions(x.Database);
        if (ours.FirstOrDefault(s => Regex.IsMatch(s, @"\b(DATABASE|SCHEMA)\b", RegexOptions.IgnoreCase) && mine.IsMatch(s)) is { } dbLevel) return Short(dbLevel);
        var replayed = ours.GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        foreach (var s in all)
        {
            if (replayed.TryGetValue(s, out int n) && n > 0) { replayed[s] = n - 1; continue; }
            if (mine.IsMatch(s)) return Short(s);
        }
        await using var sql = await Open(x.Connection, x.Ct);
        var others = (await Column(sql, "SHOW DATABASES", x.Ct)).Where(d => d != x.Database).Select(Mentions).ToList();
        return ours.FirstOrDefault(s => others.Any(o => o.IsMatch(s))) is { } foreign ? Short(foreign) : null;
    }
    static string Short(string s) => s.Length > 200 ? s[..200] + "…" : s;

    static Regex Mentions(string db)
    {
        var name = Regex.Escape(db);
        return new Regex($@"(?:`{Regex.Escape(db.Replace("`", "``"))}`|(?<![\w$`.]){name})\s*\.|\b(?:DATABASE|SCHEMA)\s+(?:/\*.*?\*/\s*)?(?:IF\s+(?:NOT\s+)?EXISTS\s+)?`?{name}(?![\w$])", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }

    /// <summary>Reads the statements from mysqlbinlog text output, without its comments and session boilerplate.</summary>
    static IEnumerable<string> Statements(string file)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var line in File.ReadLines(file))
        {
            if (sb.Length == 0 && (line.StartsWith('#') || line.StartsWith("DELIMITER") || line.StartsWith("/*!"))) continue;
            sb.Append(line).Append('\n');
            if (line.TrimEnd().EndsWith("/*!*/;"))
            {
                var s = sb.ToString().Trim();
                s = s[..^"/*!*/;".Length].Trim();
                sb.Clear();
                if (s != "" && !Regex.IsMatch(s, @"^(SET\s|BEGIN$|COMMIT|ROLLBACK|use\s)", RegexOptions.IgnoreCase)) yield return s;
            }
        }
        if (sb.ToString().Trim() is { Length: > 0 } rest) yield return rest;
    }

    public async Task CheckTarget(Connection c, string database, RestoreRequest r, CancellationToken ct)
    {
        if (SystemDbs.Contains(database)) throw new UserError($"{database} is a MySQL system database and cannot be a restore target.");
        await using var sql = await Open(c, ct);
        if ((await Column(sql, "SHOW DATABASES", ct)).Contains(database) && !r.Overwrite)
            throw new UserError($"The database {database} already exists. Choose another name, or allow overwriting.");
    }

    public async Task Restore(RestoreContext x)
    {
        var client = await Client.Find(x.Connection, "mysql", x.Ct);
        var options = client.OptionFile(x.Connection, x.WorkDir);
        var full = x.Pieces[0];
        string[] binaryMode = client.Has("binary-mode") ? ["--binary-mode"] : [];
        // Prepare and check the replay script before the target is touched.
        string? replay = null;
        if (x.Pieces.Count > 1)
        {
            replay = Path.Combine(x.WorkDir, "replay.sql");
            var files = new List<string>();
            foreach (var p in x.Pieces.Skip(1)) files.AddRange(p.Record.Meta["files"].Split(',').Select(f => Path.Combine(p.Folder, f)));
            bool rename = x.TargetDatabase != x.SourceDatabase;
            var reader = await Client.Find(x.Connection, "mysqlbinlog", x.Ct);
            if (rename && !reader.Has("rewrite-db")) throw new UserError("Restoring incremental backups under another name needs the MySQL 5.7 client tools or newer. Set their folder on the connection, or restore under the original name.");
            var args = new List<string> { "--no-defaults", "--start-position=" + x.Pieces[1].Record.Meta["startPos"] };
            if (reader.Has("skip-gtids")) args.Add("--skip-gtids");
            if (rename) args.Add($"--rewrite-db={x.SourceDatabase}->{x.TargetDatabase}");
            args.Add("--database=" + (reader.Maria ? x.SourceDatabase : x.TargetDatabase)); // MySQL filters after renaming, MariaDB before.
            if (x.Request.StopAt is { } stop) args.Add("--stop-datetime=" + stop.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            await Tool.Run(reader.Exe, [.. args, .. files], x.Ct, stdoutFile: replay);
            if (rename && Statements(replay).FirstOrDefault(s => Mentions(x.SourceDatabase).IsMatch(s)) is { } bad)
                throw new UserError($"This backup holds a statement that names {x.SourceDatabase} directly, so replaying it into {x.TargetDatabase} would change the original database. Restore under the original name, or pick an earlier backup. Statement: {Short(bad)}");
        }
        await using var sql = await Open(x.Connection, x.Ct);
        await Exec(sql, $"DROP DATABASE IF EXISTS {Q(x.TargetDatabase)}", x.Ct);
        var charset = full.Record.Meta.GetValueOrDefault("charset", ""); var collation = full.Record.Meta.GetValueOrDefault("collation", "");
        bool plain = Regex.IsMatch(charset, "^[a-z0-9_]+$") && Regex.IsMatch(collation, "^[a-z0-9_]+$");
        await Exec(sql, $"CREATE DATABASE {Q(x.TargetDatabase)}" + (plain ? $" CHARACTER SET {charset} COLLATE {collation}" : ""), x.Ct);
        x.Log("Restoring the full backup.");
        await Tool.Run(client.Exe, [options, "--default-character-set=utf8mb4", .. binaryMode, "--database=" + x.TargetDatabase], x.Ct,
            stdinFile: Path.Combine(full.Folder, full.Record.Meta["file"]));
        if (replay is null) return;
        x.Log($"Replaying {x.Pieces.Count - 1} incremental backups.");
        await Tool.Run(client.Exe, [options, .. binaryMode], x.Ct, stdinFile: replay);
    }
}
