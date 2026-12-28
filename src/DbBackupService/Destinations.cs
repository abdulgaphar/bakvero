using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Azure.Storage.Blobs;
using FluentFTP;
using Renci.SshNet;

namespace DbBackup;

/// <summary>A place that stores backup files. Names are plain file names inside the configured folder.</summary>
public interface IStorage : IDisposable
{
    Task Upload(string localFile, string name, CancellationToken ct);
    Task Download(string name, string localFile, CancellationToken ct);
    /// <summary>Succeeds when the file is already gone.</summary>
    Task Delete(string name, CancellationToken ct);
}

public static class Storage
{
    /// <summary>Opens a destination. The persist callback saves values the destination learns, such as renewed tokens.</summary>
    public static IStorage Open(Destination d, Action<Destination> persist) => d.Kind switch
    {
        "folder" => new FolderStorage(d),
        "ftp" => new FtpStorage(d),
        "sftp" => new SftpStorage(d, persist),
        "s3" or "s3compatible" or "b2" => new S3Storage(d),
        "azure" => new AzureStorage(d),
        "onedrive" or "onedrivebusiness" => new OneDriveStorage(d, persist),
        "googledrive" => new GoogleDriveStorage(d, persist),
        "dropbox" => new DropboxStorage(d, persist),
        "box" => new BoxStorage(d, persist),
        "yandex" => new YandexStorage(d, persist),
        _ => throw new UserError($"Unknown destination type \"{d.Kind}\"."),
    };

    /// <summary>Writes, reads back and deletes a small file.</summary>
    public static async Task Test(Destination d, Action<Destination> persist, string tempDir, CancellationToken ct)
    {
        Directory.CreateDirectory(tempDir);
        var name = $"dbbackup-test-{Store.NewId()}.txt";
        var a = Path.Combine(tempDir, name); var b = a + ".back";
        try
        {
            await File.WriteAllTextAsync(a, "Connection test " + name, ct);
            using var s = Open(d, persist);
            await s.Upload(a, name, ct);
            try { await s.Download(name, b, ct); }
            finally { await s.Delete(name, ct); }
            if (await File.ReadAllTextAsync(a, ct) != await File.ReadAllTextAsync(b, ct)) throw new UserError("The test file came back different from what was sent.");
        }
        finally { File.Delete(a); File.Delete(b); }
    }

    public static string Prefix(ConfigItem d) => d.Get("folder").Replace('\\', '/').Trim('/') is { Length: > 0 } f ? f + "/" : "";
}

public class FolderStorage : IStorage
{
    readonly string _path; string? _share;
    public FolderStorage(Destination d)
    {
        _path = d.Require("path");
        if (!Path.IsPathFullyQualified(_path)) throw new UserError($"{d.Name}: enter a full path, not \"{_path}\".");
        if (OperatingSystem.IsWindows() && d.Get("user") != "" && _path.StartsWith(@"\\")) Connect(d);
    }
    public async Task Upload(string localFile, string name, CancellationToken ct)
    {
        Directory.CreateDirectory(_path);
        var target = Path.Combine(_path, name); var part = target + ".part";
        try
        {
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write))
            {
                await Tool.CopyInto(localFile, output, ct);
                output.Flush(true);
            }
            File.Move(part, target, true);
        }
        catch { File.Delete(part); throw; }
    }
    public async Task Download(string name, string localFile, CancellationToken ct)
    { await using var output = File.Create(localFile); await Tool.CopyInto(Path.Combine(_path, name), output, ct); }
    public Task Delete(string name, CancellationToken ct)
    {
        // File.Delete ignores a missing file but not a missing folder, which may mean an unplugged disk.
        File.Delete(Path.Combine(_path, name));
        return Task.CompletedTask;
    }

    void Connect(Destination d)
    {
        var parts = _path.TrimStart('\\').Split('\\');
        if (parts.Length < 2) throw new UserError($"{d.Name}: a network path needs a server and a share.");
        var share = $@"\\{parts[0]}\{parts[1]}";
        int code = WNetAddConnection2(new NetResource { Type = 1, RemoteName = share }, d.Get("password"), d.Get("user"), 0);
        // 1219: this service is already connected to that server with another sign-in, which may still work.
        if (code != 0 && code != 1219) throw new UserError($"{d.Name}: could not connect to {share}: {new System.ComponentModel.Win32Exception(code).Message}");
        if (code == 0) _share = share;
    }
    // The connection stays open, because another job may be using the same share.
    public void Dispose() => _share = null;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    class NetResource { public int Scope, Type, DisplayType, Usage; public string? LocalName, RemoteName, Comment, Provider; }
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    static extern int WNetAddConnection2(NetResource resource, string password, string user, int flags);
}

public class FtpStorage(Destination d) : IStorage
{
    AsyncFtpClient? _client;
    async Task<AsyncFtpClient> Client(CancellationToken ct)
    {
        if (_client != null) return _client;
        var mode = d.Get("security", "explicit") switch
        { "implicit" => FtpEncryptionMode.Implicit, "none" => FtpEncryptionMode.None, _ => FtpEncryptionMode.Explicit };
        var c = new AsyncFtpClient(d.Require("host"), d.Get("user", "anonymous"), d.Get("password"), d.Int("port", mode == FtpEncryptionMode.Implicit ? 990 : 21));
        c.Config.EncryptionMode = mode;
        c.Config.DataConnectionEncryption = mode != FtpEncryptionMode.None;
        c.Config.RetryAttempts = 1;
        var pinned = d.Get("fingerprint").Replace(":", "").Replace(" ", "");
        string? refused = null;
        c.ValidateCertificate += (_, e) =>
        {
            var actual = e.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
            e.Accept = pinned == "" ? e.PolicyErrors == System.Net.Security.SslPolicyErrors.None : pinned.Equals(actual, StringComparison.OrdinalIgnoreCase);
            if (!e.Accept) refused = actual;
        };
        try { await c.Connect(ct); }
        catch (Exception e) when (refused != null)
        {
            await c.DisposeAsync();
            throw new UserError($"The FTP server's certificate is not trusted ({e.Message}). If you recognise it, enter its SHA-256 fingerprint: {refused}");
        }
        catch { await c.DisposeAsync(); throw; }
        return _client = c;
    }
    string Remote(string name) => Storage.Prefix(d) + name;
    public async Task Upload(string localFile, string name, CancellationToken ct)
    {
        var c = await Client(ct);
        var part = Remote(name) + ".part";
        if (await c.UploadFile(localFile, part, FtpRemoteExists.Overwrite, true, FtpVerify.None, null, ct) != FtpStatus.Success) throw new IOException("The FTP upload failed.");
        long size = await c.GetFileSize(part, -1, ct), expected = new FileInfo(localFile).Length;
        if (size >= 0 && size != expected) throw new IOException($"The FTP server stored {size} of {expected} bytes.");
        if (!await c.MoveFile(part, Remote(name), FtpRemoteExists.Overwrite, ct)) throw new IOException("The FTP server did not rename the uploaded file.");
    }
    public async Task Download(string name, string localFile, CancellationToken ct)
    {
        if (await (await Client(ct)).DownloadFile(localFile, Remote(name), FtpLocalExists.Overwrite, FtpVerify.None, null, ct) != FtpStatus.Success) throw new IOException("The FTP download failed.");
    }
    public async Task Delete(string name, CancellationToken ct)
    { var c = await Client(ct); if (await c.FileExists(Remote(name), ct)) await c.DeleteFile(Remote(name), ct); }
    public void Dispose() => _client?.Dispose();
}

public class SftpStorage(Destination d, Action<Destination> persist) : IStorage
{
    SftpClient? _client;
    async Task<SftpClient> Client(CancellationToken ct)
    {
        if (_client != null) return _client;
        var methods = new List<AuthenticationMethod>(); var user = d.Require("user");
        if (d.Get("privateKey") is { Length: > 0 } key)
        {
            var stream = new MemoryStream(Encoding.UTF8.GetBytes(key.Replace("\r\n", "\n").Trim() + "\n"));
            methods.Add(new PrivateKeyAuthenticationMethod(user, d.Get("passphrase") is { Length: > 0 } p ? new PrivateKeyFile(stream, p) : new PrivateKeyFile(stream)));
        }
        if (d.Get("password") is { Length: > 0 } pw) methods.Add(new PasswordAuthenticationMethod(user, pw));
        if (methods.Count == 0) throw new UserError($"{d.Name}: enter a password or a private key.");
        var c = new SftpClient(new Renci.SshNet.ConnectionInfo(d.Require("host"), d.Int("port", 22), user, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(30) });
        var pinned = d.Get("fingerprint").Replace("SHA256:", "").TrimEnd('='); string? seen = null; bool refused = false;
        c.HostKeyReceived += (_, e) => { seen = e.FingerPrintSHA256.TrimEnd('='); e.CanTrust = pinned == "" || pinned == seen; refused = !e.CanTrust; };
        try { await c.ConnectAsync(ct); }
        catch (Exception) when (refused)
        { c.Dispose(); throw new UserError($"{d.Name}: the SFTP server's host key has changed to SHA256:{seen}. Update the fingerprint only if you know why it changed."); }
        catch { c.Dispose(); throw; }
        if (pinned == "" && seen != null) { d.Settings["fingerprint"] = "SHA256:" + seen; persist(d); }
        return _client = c;
    }
    string Remote(string name) => (d.Get("folder").Replace('\\', '/').TrimEnd('/') is { Length: > 0 } f ? f + "/" : "") + name;
    public async Task Upload(string localFile, string name, CancellationToken ct)
    {
        var c = await Client(ct);
        var path = d.Get("folder").StartsWith('/') ? "/" : "";
        foreach (var part in Storage.Prefix(d).Split('/', StringSplitOptions.RemoveEmptyEntries))
        { path += part; if (!await c.ExistsAsync(path, ct)) await c.CreateDirectoryAsync(path, ct); path += "/"; }
        var temp = Remote(name) + ".part";
        await using (var f = File.OpenRead(localFile)) await c.UploadFileAsync(f, temp, ct);
        long size = (await c.GetAsync(temp, ct)).Length, expected = new FileInfo(localFile).Length;
        if (size != expected) throw new IOException($"The SFTP server stored {size} of {expected} bytes.");
        if (await c.ExistsAsync(Remote(name), ct)) await c.DeleteFileAsync(Remote(name), ct);
        await c.RenameFileAsync(temp, Remote(name), ct);
    }
    public async Task Download(string name, string localFile, CancellationToken ct)
    { var c = await Client(ct); await using var f = File.Create(localFile); await c.DownloadFileAsync(Remote(name), f, ct); }
    public async Task Delete(string name, CancellationToken ct)
    { var c = await Client(ct); if (await c.ExistsAsync(Remote(name), ct)) await c.DeleteFileAsync(Remote(name), ct); }
    public void Dispose() => _client?.Dispose();
}

public class S3Storage : IStorage
{
    readonly AmazonS3Client _client; readonly string _bucket, _prefix;
    public S3Storage(Destination d)
    {
        var region = d.Get("region", "us-east-1");
        var config = new AmazonS3Config { MaxErrorRetry = 5 };
        if (d.Kind == "s3") config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region);
        else
        {
            config.ServiceURL = d.Kind == "b2" ? $"https://s3.{d.Require("region")}.backblazeb2.com" : d.Require("endpoint");
            config.ForcePathStyle = true;
            config.AuthenticationRegion = region;
            // Many S3-compatible services reject the newer default checksums.
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        _client = new AmazonS3Client(new BasicAWSCredentials(d.Require("accessKey"), d.Require("secretKey")), config);
        _bucket = d.Require("bucket"); _prefix = Storage.Prefix(d);
    }
    public async Task Upload(string localFile, string name, CancellationToken ct)
    {
        long size = new FileInfo(localFile).Length;
        using var t = new TransferUtility(_client);
        // S3 allows 10,000 parts, so the part size grows with the file.
        await t.UploadAsync(new TransferUtilityUploadRequest
        { BucketName = _bucket, Key = _prefix + name, FilePath = localFile, PartSize = Math.Max(16L << 20, size / 9000 + 1) }, ct);
        var stored = (await _client.GetObjectMetadataAsync(_bucket, _prefix + name, ct)).ContentLength;
        if (stored != size) throw new IOException($"The storage service kept {stored} of {size} bytes.");
    }
    public async Task Download(string name, string localFile, CancellationToken ct)
    {
        using var r = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = _prefix + name }, ct);
        await using var f = File.Create(localFile);
        await r.ResponseStream.CopyToAsync(f, ct);
    }
    public async Task Delete(string name, CancellationToken ct) => await _client.DeleteObjectAsync(_bucket, _prefix + name, ct);
    public void Dispose() => _client.Dispose();
}

public class AzureStorage(Destination d) : IStorage
{
    readonly BlobContainerClient _container = new(d.Require("connectionString"), d.Require("container"));
    BlobClient Blob(string name) => _container.GetBlobClient(Storage.Prefix(d) + name);
    public async Task Upload(string localFile, string name, CancellationToken ct)
    {
        await using var f = File.OpenRead(localFile);
        await Blob(name).UploadAsync(f, new Azure.Storage.Blobs.Models.BlobUploadOptions
        {
            // A blob allows 50,000 blocks.
            TransferOptions = new() { MaximumTransferSize = Math.Max(16L << 20, f.Length / 45_000 + 1), InitialTransferSize = 16L << 20, MaximumConcurrency = 4 },
        }, ct);
    }
    public async Task Download(string name, string localFile, CancellationToken ct) => await Blob(name).DownloadToAsync(localFile, ct);
    public async Task Delete(string name, CancellationToken ct) => await Blob(name).DeleteIfExistsAsync(cancellationToken: ct);
    public void Dispose() { }
}
