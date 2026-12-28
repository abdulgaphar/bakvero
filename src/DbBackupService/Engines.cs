using System.Diagnostics;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Text;

namespace DbBackup;

public class BackupContext
{
    public required Job Job { get; init; }
    public required Connection Connection { get; init; }
    public required string Database { get; init; }
    public required BackupType Requested { get; init; }
    /// <summary>Usable backups of the current chain, oldest first. Empty means a full backup is needed.</summary>
    public required List<BackupRecord> Chain { get; init; }
    public required string WorkDir { get; init; }
    public required string DataDir { get; init; }
    public required string BackupId { get; init; }
    public required Action<string> Log { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Payload is a file or a folder that gets zipped. An engine that writes the zip itself sets IsZip.</summary>
public record EngineResult(BackupType Type, string Payload, Dictionary<string, string> Meta, bool IsZip = false, List<string>? Warnings = null);
public record RestorePiece(BackupRecord Record, string Folder);

public class RestoreContext
{
    public required Connection Connection { get; init; }
    public required string SourceDatabase { get; init; }
    public required string TargetDatabase { get; init; }
    public required List<RestorePiece> Pieces { get; init; }
    public required RestoreRequest Request { get; init; }
    public required string WorkDir { get; init; }
    public required Action<string> Log { get; init; }
    public CancellationToken Ct { get; init; }
}

public interface IEngine
{
    Task Test(Connection c, CancellationToken ct);
    Task<List<string>> ListDatabases(Connection c, CancellationToken ct);
    BackupType[] Types(Connection c);
    Task<EngineResult> Backup(BackupContext x);
    /// <summary>Cheap checks that must pass before anything is downloaded.</summary>
    Task CheckTarget(Connection c, string database, RestoreRequest r, CancellationToken ct);
    Task Restore(RestoreContext x);
}

public static class Engines
{
    static readonly Dictionary<string, IEngine> Map = new()
    {
        ["sqlserver"] = new SqlServerEngine(), ["mysql"] = new MySqlEngine(),
        ["postgresql"] = new PostgresEngine(), ["files"] = new FilesEngine(),
    };
    public static IEngine For(string kind) => Map.TryGetValue(kind, out var e) ? e : throw new UserError($"Unknown connection type \"{kind}\".");

    /// <summary>Lists what must be restored, in order, to reach the target backup.</summary>
    public static List<BackupRecord> Plan(BackupRecord target, List<BackupRecord> chain)
    {
        int end = chain.FindIndex(b => b.Id == target.Id);
        var upTo = chain.Take(end + 1).ToList();
        if (upTo.Count == 0 || upTo[0].Type != BackupType.Full)
            throw new UserError("The full backup that this backup depends on is no longer available.");
        if (target.Type == BackupType.Full) return [target];
        if (target.Type == BackupType.Differential) return [upTo[0], target];
        if (target.Type == BackupType.Incremental)
        {
            for (int i = 1; i < upTo.Count; i++)
                if (upTo[i].Meta.GetValueOrDefault("parent") != upTo[i - 1].Id)
                    throw new UserError("An incremental backup is missing from the chain, so this backup cannot be restored.");
            return upTo;
        }
        var plan = new List<BackupRecord> { upTo[0] };
        var diff = upTo.LastOrDefault(b => b.Type == BackupType.Differential);
        if (diff != null) plan.Add(diff);
        decimal reached = Lsn(plan[^1], "lastLsn");
        foreach (var log in upTo.Where(b => b.Type == BackupType.Log && Lsn(b, "lastLsn") > reached || b.Id == target.Id))
        {
            if (Lsn(log, "firstLsn") > reached)
                throw new UserError("A transaction log backup is missing from the chain, so this backup cannot be restored.");
            plan.Add(log);
            reached = Lsn(log, "lastLsn");
        }
        return plan;
    }
    public static decimal Lsn(BackupRecord b, string key) =>
        decimal.Parse(b.Meta.GetValueOrDefault(key, "0"), System.Globalization.CultureInfo.InvariantCulture);
}

public static class Tool
{
    /// <summary>Uses the given folder, then PATH, then the usual install folders.</summary>
    public static string Find(string folder, string name, string family)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        if (folder != "")
        {
            var path = Path.Combine(folder, file);
            return File.Exists(path) ? path : throw new UserError($"{file} was not found in {folder}.");
        }
        var inPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(p => Path.Combine(p.Trim('"'), file)).FirstOrDefault(File.Exists);
        return inPath ?? Folders(family).Select(f => Path.Combine(f, file)).FirstOrDefault(File.Exists)
            ?? throw new UserError($"{file} was not found on this computer. Install the {(family == "mysql" ? "MySQL" : "PostgreSQL")} client tools, or set their bin folder on the connection.");
    }

    /// <summary>Folders on this computer that hold client tools, newest version first.</summary>
    public static List<string> Folders(string family)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var programs = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }.Select(Environment.GetFolderPath).Where(p => p != "").Distinct();
        var disk = Path.GetPathRoot(Environment.SystemDirectory)!;
        var parents = family == "mysql"
            ? programs.SelectMany(p => new[] { Path.Combine(p, "MySQL"), p }).Concat([disk + @"wamp64\bin\mysql", disk + @"wamp\bin\mysql", disk + @"laragon\bin\mysql", disk + "xampp"])
            : programs.Select(p => Path.Combine(p, "PostgreSQL"));
        var exe = family == "mysql" ? "mysqldump.exe" : "pg_dump.exe";
        return parents.Where(Directory.Exists).SelectMany(Children).SelectMany(d => new[] { Path.Combine(d, "bin"), d })
            .Where(d => File.Exists(Path.Combine(d, exe))).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(ToolVersion).ToList();

        static string[] Children(string d) { try { return Directory.GetDirectories(d); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; } }
        Version ToolVersion(string d) => System.Text.RegularExpressions.Regex.Match(d, @"\d+(\.\d+){1,3}") is { Success: true } m ? Version.Parse(m.Value)
            : System.Text.RegularExpressions.Regex.Match(d, @"\d+") is { Success: true } n && int.TryParse(n.Value, out var major) ? new(major, 0) : new(0, 0);
    }

    /// <summary>Runs a command line tool. Output goes to stdoutFile when given, otherwise it is returned.</summary>
    public static async Task<string> Run(string exe, IEnumerable<string> args, CancellationToken ct,
        Dictionary<string, string>? env = null, string? stdoutFile = null, string? stdinFile = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true, StandardErrorEncoding = Encoding.UTF8,
        };
        if (stdoutFile is null) psi.StandardOutputEncoding = Encoding.UTF8;
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env ?? []) psi.Environment[k] = v;
        Process p;
        try { p = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new UserError($"{Path.GetFileName(exe)} could not be started. Install the database client tools and set their bin folder on the connection.");
        }
        using (p)
        {
            using var kill = ct.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
            var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
            var stdout = stdoutFile is null ? p.StandardOutput.ReadToEndAsync(CancellationToken.None) : CopyOut();
            try
            {
                if (stdinFile != null) { await using var f = File.OpenRead(stdinFile); await f.CopyToAsync(p.StandardInput.BaseStream, ct); }
                p.StandardInput.Close();
            }
            catch (IOException) { /* The tool exited early. Its exit code and stderr explain why. */ }
            var text = await stdout; var error = await stderr;
            await p.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            if (p.ExitCode != 0)
            {
                error = error.Trim();
                throw new UserError($"{Path.GetFileName(exe)} failed (exit code {p.ExitCode}): {(error.Length > 2000 ? error[^2000..] : error)}");
            }
            return text;

            async Task<string> CopyOut()
            {
                await using var f = File.Create(stdoutFile);
                await p.StandardOutput.BaseStream.CopyToAsync(f, CancellationToken.None);
                return "";
            }
        }
    }

    public static string SafeName(string s)
    {
        var clean = new string(s.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_').ToArray()).Trim('.');
        return clean == "" ? "backup" : clean.Length > 60 ? clean[..60] : clean;
    }

    public static async Task CopyInto(string source, Stream target, CancellationToken ct)
    {
        await using var f = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await f.CopyToAsync(target, ct);
    }
}

public class FilesEngine : IEngine
{
    public Task Test(Connection c, CancellationToken ct) => Task.CompletedTask;
    public Task<List<string>> ListDatabases(Connection c, CancellationToken ct) => Task.FromResult(new List<string> { "files" });
    public BackupType[] Types(Connection c) => [BackupType.Full];

    public async Task<EngineResult> Backup(BackupContext x)
    {
        if (x.Job.Paths.Count == 0) throw new UserError("Add at least one file or folder to the job.");
        var zipPath = Path.Combine(x.WorkDir, "payload.zip");
        var warnings = new List<string>();
        int files = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var stream = File.Create(zipPath))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var path in x.Job.Paths)
            {
                var full = Path.GetFullPath(path);
                // Each source gets its own top folder, so two sources with equal names cannot collide.
                var root = Tool.SafeName(Path.GetFileName(full.TrimEnd('/', '\\')));
                for (int i = 2; !used.Add(root); i++) root = Tool.SafeName(Path.GetFileName(full.TrimEnd('/', '\\'))) + "_" + i;
                if (File.Exists(full)) await Add(zip, full, root);
                else if (Directory.Exists(full))
                {
                    zip.CreateEntry(root + "/");
                    await Walk(zip, new DirectoryInfo(full), root);
                }
                else throw new UserError($"{path} does not exist or the service account cannot read it.");
            }
        }
        if (files == 0 && warnings.Count > 0) throw new UserError("No file could be read. " + warnings[0]);
        x.Log($"Added {files} files.");
        return new(BackupType.Full, zipPath, new() { ["files"] = files.ToString() }, true, warnings);

        async Task Walk(ZipArchive zip, DirectoryInfo dir, string prefix)
        {
            List<FileSystemInfo> entries;
            try { entries = dir.EnumerateFileSystemInfos().ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warnings.Add($"Skipped {dir.FullName}: {e.Message}"); return; }
            foreach (var entry in entries)
            {
                x.Ct.ThrowIfCancellationRequested();
                if (x.Job.Excludes.Any(p => FileSystemName.MatchesSimpleExpression(p, entry.Name) || p.Equals(entry.FullName, StringComparison.OrdinalIgnoreCase))) continue;
                if (entry.LinkTarget != null) { warnings.Add($"Skipped link {entry.FullName}"); continue; }
                var name = prefix + "/" + entry.Name;
                if (entry is DirectoryInfo sub) { zip.CreateEntry(name + "/"); await Walk(zip, sub, name); }
                else await Add(zip, entry.FullName, name);
            }
        }

        async Task Add(ZipArchive zip, string path, string name)
        {
            FileStream source;
            try { source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warnings.Add($"Skipped {path}: {e.Message}"); return; }
            await using (source)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                var time = File.GetLastWriteTime(path);
                if (time.Year is >= 1980 and <= 2107) entry.LastWriteTime = time;
                await using var target = entry.Open();
                await source.CopyToAsync(target, x.Ct);
                files++;
            }
        }
    }

    public Task CheckTarget(Connection c, string database, RestoreRequest r, CancellationToken ct) { CheckFolder(r); return Task.CompletedTask; }

    public static string CheckFolder(RestoreRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.TargetPath) || !Path.IsPathFullyQualified(r.TargetPath)) throw new UserError("Enter the full path of the folder to restore into.");
        if (Directory.Exists(r.TargetPath) && Directory.EnumerateFileSystemEntries(r.TargetPath).Any() && !r.Overwrite)
            throw new UserError("The target folder is not empty. Choose an empty folder, or allow overwriting.");
        return r.TargetPath;
    }

    public async Task Restore(RestoreContext x)
    {
        var target = CheckFolder(x.Request);
        var source = x.Pieces[^1].Folder;
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            x.Ct.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), x.Request.Overwrite);
        }
        x.Log($"Restored files to {target}.");
        await Task.CompletedTask;
    }
}
