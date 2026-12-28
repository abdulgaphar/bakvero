using System.IO.Pipes;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DbBackup.App;

public class ServiceDown() : Exception("The backup service is not running.");

/// <summary>Talks to the backup service over its local channel. Windows only lets administrators open it.</summary>
public class Client
{
    const string Channel = "DbBackupService";
    readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, ConnectCallback = async (_, ct) => await Connect(ct) }) { BaseAddress = new("http://localhost/api/v1/"), Timeout = TimeSpan.FromMinutes(5) };

    static async Task<Stream> Connect(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            var data = Environment.GetEnvironmentVariable("DBBACKUP_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Channel);
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(data, "service.sock")), ct); return new NetworkStream(socket, true); }
            catch { socket.Dispose(); throw; }
        }
        var pipe = new NamedPipeClientStream(".", Channel, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            await pipe.ConnectAsync(3000, ct);
            // Another program could open a pipe with this name while the service is stopped. Never send credentials to it.
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server == 0 || server != ServiceProcess())
                throw new IOException("Another program is using the channel of the backup service. Restart the service, then try again.");
            return pipe;
        }
        catch { await pipe.DisposeAsync(); throw; }
    }

    [DllImport("kernel32", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
    [DllImport("advapi32", SetLastError = true)] static extern bool QueryServiceStatusEx(IntPtr service, int level, uint[] status, int size, out int needed);
    [DllImport("advapi32")] static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>The process that Windows runs for the service, or 0.</summary>
    static uint ServiceProcess()
    {
        const uint connect = 1, query = 4; const int processId = 7;
        var manager = OpenSCManagerW(null, null, connect);
        if (manager == 0) return 0;
        var service = OpenServiceW(manager, Channel, query);
        try
        {
            var status = new uint[9]; // SERVICE_STATUS_PROCESS
            return service != 0 && QueryServiceStatusEx(service, 0, status, status.Length * sizeof(uint), out _) ? status[processId] : 0;
        }
        finally { if (service != 0) CloseServiceHandle(service); CloseServiceHandle(manager); }
    }

    async Task<T> Send<T>(HttpMethod method, string path, object? body)
    {
        HttpResponseMessage r;
        try { r = await _http.SendAsync(new(method, path) { Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: Json.Options) }); }
        catch (HttpRequestException e) when (OperatingSystem.IsWindows() && e.InnerException is IOException or UnauthorizedAccessException) { throw new UserError(e.InnerException!.Message); }
        catch (HttpRequestException) { throw new ServiceDown(); }
        catch (TimeoutException) { throw new ServiceDown(); }
        using (r)
        {
            var text = await r.Content.ReadAsStringAsync();
            if (r.IsSuccessStatusCode) return Json.Read<T>(text);
            string? message = null;
            try { message = JsonDocument.Parse(text).RootElement.GetProperty("error").GetString(); } catch (Exception e) when (e is JsonException or KeyNotFoundException) { }
            throw new UserError(message ?? $"The service answered with error {(int)r.StatusCode}.");
        }
    }
    public Task<T> Get<T>(string path) => Send<T>(HttpMethod.Get, path, null);
    public Task<T> Post<T>(string path, object? body = null) => Send<T>(HttpMethod.Post, path, body ?? new { });
    public Task Post(string path, object? body = null) => Post<JsonElement>(path, body);
    public Task Put(string path, object body) => Send<JsonElement>(HttpMethod.Put, path, body);
    public Task Delete(string path) => Send<JsonElement>(HttpMethod.Delete, path, null);
    /// <summary>Creates the item when it has no id, otherwise updates it.</summary>
    public Task Save(string path, string id, object body) => id == "" ? Post(path, body) : Put($"{path}/{id}", body);
}

public record SettingsInfo(AppSettings Settings, string CallbackUrl, string WebUrl, bool HasPassword, string DataDir, string Version, bool HasApiKey);
public record CodesInfo(bool Ready, string SentTo, int RecoveryLeft, Notifier? Mail);
