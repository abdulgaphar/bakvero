using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DbBackup;

/// <summary>Sign-in details for each cloud drive. The user registers an app with the provider and enters its id and secret.</summary>
public record OAuthProvider(string AuthorizeUrl, string TokenUrl, string Scope, string Extra = "")
{
    /// <summary>Tests set this to send every provider request to a local stand-in.</summary>
    public static readonly string TestBase = Environment.GetEnvironmentVariable("DBBACKUP_TEST_CLOUD") ?? "";
    public static string Host(string url) => TestBase == "" || url.StartsWith(TestBase) ? url : TestBase + "/" + new Uri(url).Host + new Uri(url).PathAndQuery;

    public static OAuthProvider For(string kind) => kind switch
    {
        "onedrive" => new("https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize", "https://login.microsoftonline.com/consumers/oauth2/v2.0/token", "Files.ReadWrite offline_access"),
        "onedrivebusiness" => new("https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize", "https://login.microsoftonline.com/organizations/oauth2/v2.0/token", "Files.ReadWrite offline_access"),
        "googledrive" => new("https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token", "https://www.googleapis.com/auth/drive.file", "&access_type=offline&prompt=consent"),
        "dropbox" => new("https://www.dropbox.com/oauth2/authorize", "https://api.dropboxapi.com/oauth2/token", "files.content.write files.content.read", "&token_access_type=offline"),
        "box" => new("https://account.box.com/api/oauth2/authorize", "https://api.box.com/oauth2/token", ""),
        "yandex" => new("https://oauth.yandex.com/authorize", "https://oauth.yandex.com/token", ""),
        _ => throw new UserError("This destination does not use a sign-in."),
    };

    public string SignInUrl(Destination d, string redirect, string state) =>
        $"{AuthorizeUrl}?response_type=code&client_id={Uri.EscapeDataString(d.Require("clientId"))}&redirect_uri={Uri.EscapeDataString(redirect)}&state={state}"
        + (Scope == "" ? "" : "&scope=" + Uri.EscapeDataString(Scope)) + Extra;
}

public class ApiException(HttpStatusCode status, string message) : IOException(message) { public HttpStatusCode Status => status; }

/// <summary>Shared token handling and HTTP helpers for the cloud drives.</summary>
public abstract class CloudDrive(Destination d, Action<Destination> persist) : IStorage
{
    protected static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    // One refresh at a time per destination, because some providers allow each refresh token to be used only once.
    static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();
    static readonly ConcurrentDictionary<string, (string Token, DateTime Expires, string Refresh)> Tokens = new();
    protected Destination D => d;
    protected string Folder => Storage.Prefix(d).TrimEnd('/');

    public static async Task Exchange(Destination d, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = d.Require("clientId"); form["client_secret"] = d.Get("clientSecret");
        using var r = await Http.PostAsync(OAuthProvider.Host(OAuthProvider.For(d.Kind).TokenUrl), new FormUrlEncodedContent(form.Where(p => p.Value != "")), ct);
        var body = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode)
        {
            string code = "";
            try { code = JsonDocument.Parse(body).RootElement.GetProperty("error").ToString(); } catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
            if (code == "invalid_grant") throw new UserError($"{d.Name}: the sign-in has expired or was revoked. Connect the account again.");
            throw new ApiException(r.StatusCode, $"{d.Name}: sign-in failed ({(int)r.StatusCode}{(code == "" ? "" : ", " + code)}).");
        }
        using var json = JsonDocument.Parse(body);
        if (json.RootElement.TryGetProperty("refresh_token", out var refresh)) d.Settings["refreshToken"] = refresh.GetString()!;
        d.Settings["accessToken"] = json.RootElement.GetProperty("access_token").GetString()!;
        int seconds = json.RootElement.TryGetProperty("expires_in", out var e2) ? e2.GetInt32() : 3600;
        d.Settings["expires"] = DateTime.UtcNow.AddSeconds(seconds - 120).ToString("O");
    }

    async Task<string> Token(bool force, CancellationToken ct)
    {
        if (d.Get("refreshToken") == "") throw new UserError($"{d.Name}: connect the account first.");
        var gate = Locks.GetOrAdd(d.Id, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Another job may have renewed the token since this copy of the settings was read.
            if (Tokens.TryGetValue(d.Id, out var t) && t.Expires > DateTime.UtcNow && !force) return t.Token;
            if (t.Refresh is { Length: > 0 } && t.Expires != default && Expires(d) <= t.Expires) d.Settings["refreshToken"] = t.Refresh;
            if (force || Expires(d) <= DateTime.UtcNow)
            {
                await Exchange(d, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = d.Get("refreshToken") }, ct);
                persist(d);
            }
            Tokens[d.Id] = (d.Get("accessToken"), Expires(d), d.Get("refreshToken"));
            return d.Get("accessToken");
        }
        finally { gate.Release(); }
    }
    static DateTime Expires(Destination d) => DateTime.TryParse(d.Get("expires"), null, DateTimeStyles.RoundtripKind, out var t) ? t : default;
    public static void Forget(string id) => Tokens.TryRemove(id, out _);

    /// <summary>Sends a request, renewing the token once on 401 and waiting on 429 and 5xx. The request is rebuilt for each try.</summary>
    protected async Task<HttpResponseMessage> Send(Func<HttpRequestMessage> build, CancellationToken ct, bool auth = true, params HttpStatusCode[] allow)
    {
        bool renewed = false;
        for (int attempt = 0; ; attempt++)
        {
            using var request = build();
            request.RequestUri = new Uri(OAuthProvider.Host(request.RequestUri!.ToString()));
            if (auth) request.Headers.Authorization = new(D.Kind == "yandex" ? "OAuth" : "Bearer", await Token(false, ct));
            var r = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (r.IsSuccessStatusCode || (int)r.StatusCode == 308 || allow.Contains(r.StatusCode)) return r;
            using (r)
            {
                if (r.StatusCode == HttpStatusCode.Unauthorized && auth && !renewed) { renewed = true; await Token(true, ct); continue; }
                if (((int)r.StatusCode >= 500 || r.StatusCode == HttpStatusCode.TooManyRequests) && attempt < 4)
                { await Task.Delay(r.Headers.RetryAfter?.Delta is { } w && w < TimeSpan.FromMinutes(5) ? w : TimeSpan.FromSeconds(1 << attempt), ct); continue; }
                var body = await r.Content.ReadAsStringAsync(ct);
                throw new ApiException(r.StatusCode, $"{D.Name}: the service answered {(int)r.StatusCode}: {(body.Length > 300 ? body[..300] : body)}");
            }
        }
    }
    protected async Task<JsonElement> SendJson(Func<HttpRequestMessage> build, CancellationToken ct)
    { using var r = await Send(build, ct); return await r.Content.ReadFromJsonAsync<JsonElement>(ct); }
    protected static HttpRequestMessage Req(HttpMethod m, string url, object? json = null) =>
        new(m, url) { Content = json is null ? null : JsonContent.Create(json) };
    protected static async Task Save(HttpResponseMessage r, string localFile, CancellationToken ct)
    { await using var f = File.Create(localFile); await r.Content.CopyToAsync(f, ct); }
    protected static async Task<byte[]> ReadChunk(Stream s, int size, CancellationToken ct)
    { var b = new byte[Math.Min(size, s.Length - s.Position)]; await s.ReadExactlyAsync(b, ct); return b; }
    protected static ByteArrayContent Bytes(byte[] b, string? range = null)
    {
        var c = new ByteArrayContent(b);
        c.Headers.ContentType = new("application/octet-stream");
        if (range != null) c.Headers.TryAddWithoutValidation("Content-Range", range);
        return c;
    }
    protected static string PathUrl(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    public abstract Task Upload(string localFile, string name, CancellationToken ct);
    public abstract Task Download(string name, string localFile, CancellationToken ct);
    public abstract Task Delete(string name, CancellationToken ct);
    public void Dispose() { }
}

public class OneDriveStorage(Destination d, Action<Destination> p) : CloudDrive(d, p)
{
    string Item(string name) => "https://graph.microsoft.com/v1.0/me/drive/root:/" + PathUrl(Storage.Prefix(D) + name);
    public override async Task Upload(string localFile, string name, CancellationToken ct)
    {
        var session = await SendJson(() => Req(HttpMethod.Post, Item(name) + ":/createUploadSession",
            new { item = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "replace" } }), ct);
        var url = session.GetProperty("uploadUrl").GetString()!;
        await using var f = File.OpenRead(localFile);
        while (f.Position < f.Length)
        {
            long start = f.Position;
            var chunk = await ReadChunk(f, 32 * 320 * 1024, ct); // Graph needs multiples of 320 KiB.
            using var r = await Send(() => new(HttpMethod.Put, url) { Content = Bytes(chunk, $"bytes {start}-{start + chunk.Length - 1}/{f.Length}") }, ct, auth: false);
        }
    }
    public override async Task Download(string name, string localFile, CancellationToken ct)
    { using var r = await Send(() => Req(HttpMethod.Get, Item(name) + ":/content"), ct); await Save(r, localFile, ct); }
    public override async Task Delete(string name, CancellationToken ct)
    { using var r = await Send(() => Req(HttpMethod.Delete, Item(name)), ct, true, HttpStatusCode.NotFound); }
}

public class GoogleDriveStorage(Destination d, Action<Destination> p) : CloudDrive(d, p)
{
    const string Api = "https://www.googleapis.com/drive/v3/files";
    static string Esc(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'");
    async Task<string?> Find(string name, string parent, bool folder, CancellationToken ct)
    {
        var q = $"name='{Esc(name)}' and '{parent}' in parents and trashed=false and mimeType{(folder ? "=" : "!=")}'application/vnd.google-apps.folder'";
        var r = await SendJson(() => Req(HttpMethod.Get, $"{Api}?fields=files(id)&q={Uri.EscapeDataString(q)}"), ct);
        var files = r.GetProperty("files");
        return files.GetArrayLength() == 0 ? null : files[0].GetProperty("id").GetString();
    }
    async Task<string?> Parent(bool create, CancellationToken ct)
    {
        var id = "root";
        foreach (var part in Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = await Find(part, id, true, ct); var parent = id;
            if (next is null && !create) return null;
            id = next ?? (await SendJson(() => Req(HttpMethod.Post, Api + "?fields=id", new { name = part, mimeType = "application/vnd.google-apps.folder", parents = new[] { parent } }), ct)).GetProperty("id").GetString()!;
        }
        return id;
    }
    async Task<string?> FileId(string name, CancellationToken ct) => await Parent(false, ct) is { } parent ? await Find(name, parent, false, ct) : null;
    public override async Task Upload(string localFile, string name, CancellationToken ct)
    {
        var parent = await Parent(true, ct);
        // Drive allows several files with one name, so a retry removes what an earlier try left.
        await Delete(name, ct);
        string url;
        using (var start = await Send(() => Req(HttpMethod.Post, "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable", new { name, parents = new[] { parent } }), ct))
            url = start.Headers.Location!.ToString();
        await using var f = File.OpenRead(localFile);
        while (f.Position < f.Length)
        {
            long from = f.Position;
            var chunk = await ReadChunk(f, 16 << 20, ct);
            using var r = await Send(() => new(HttpMethod.Put, url) { Content = Bytes(chunk, $"bytes {from}-{from + chunk.Length - 1}/{f.Length}") }, ct, auth: false);
            // 308 reports how much was stored, which may be less than what was sent.
            if ((int)r.StatusCode == 308)
                f.Position = r.Headers.TryGetValues("Range", out var range) ? long.Parse(range.First().Split('-')[1]) + 1 : 0;
        }
    }
    public override async Task Download(string name, string localFile, CancellationToken ct)
    {
        var id = await FileId(name, ct) ?? throw new FileNotFoundException($"{name} is not in Google Drive.");
        using var r = await Send(() => Req(HttpMethod.Get, $"{Api}/{id}?alt=media"), ct);
        await Save(r, localFile, ct);
    }
    public override async Task Delete(string name, CancellationToken ct)
    { if (await FileId(name, ct) is { } id) { using var r = await Send(() => Req(HttpMethod.Delete, $"{Api}/{id}"), ct, true, HttpStatusCode.NotFound); } }
}

public class DropboxStorage(Destination d, Action<Destination> p) : CloudDrive(d, p)
{
    const string Content = "https://content.dropboxapi.com/2/files/";
    string Remote(string name) => "/" + Storage.Prefix(D) + name;
    // Header values must be ASCII. The default JSON encoder escapes everything else.
    static HttpRequestMessage Call(string url, object arg, byte[]? body)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, url);
        r.Headers.TryAddWithoutValidation("Dropbox-API-Arg", JsonSerializer.Serialize(arg));
        if (body != null) r.Content = Bytes(body);
        return r;
    }
    public override async Task Upload(string localFile, string name, CancellationToken ct)
    {
        await using var f = File.OpenRead(localFile);
        var first = await ReadChunk(f, 16 << 20, ct);
        var id = (await SendJson(() => Call(Content + "upload_session/start", new { close = false }, first), ct)).GetProperty("session_id").GetString();
        while (f.Position < f.Length)
        {
            long offset = f.Position; var chunk = await ReadChunk(f, 16 << 20, ct);
            using var _ = await Send(() => Call(Content + "upload_session/append_v2", new { cursor = new { session_id = id, offset }, close = false }, chunk), ct);
        }
        var done = await SendJson(() => Call(Content + "upload_session/finish", new { cursor = new { session_id = id, offset = f.Length }, commit = new { path = Remote(name), mode = "overwrite", mute = true } }, []), ct);
        if (done.GetProperty("size").GetInt64() != f.Length) throw new IOException("Dropbox stored a different size than was sent.");
    }
    public override async Task Download(string name, string localFile, CancellationToken ct)
    { using var r = await Send(() => Call(Content + "download", new { path = Remote(name) }, null), ct); await Save(r, localFile, ct); }
    public override async Task Delete(string name, CancellationToken ct)
    {
        using var r = await Send(() => Req(HttpMethod.Post, "https://api.dropboxapi.com/2/files/delete_v2", new { path = Remote(name) }), ct, true, HttpStatusCode.Conflict);
        if (r.StatusCode == HttpStatusCode.Conflict && await r.Content.ReadAsStringAsync(ct) is var body && !body.Contains("not_found"))
            throw new ApiException(r.StatusCode, $"{D.Name}: Dropbox could not delete {name}: {body}");
    }
}

public class BoxStorage(Destination d, Action<Destination> p) : CloudDrive(d, p)
{
    const string Api = "https://api.box.com/2.0/", UploadApi = "https://upload.box.com/api/2.0/files/";
    async Task<string?> Find(string parent, string name, string type, CancellationToken ct)
    {
        for (int offset = 0; ; offset += 1000)
        {
            var r = await SendJson(() => Req(HttpMethod.Get, $"{Api}folders/{parent}/items?fields=id,type,name&limit=1000&offset={offset}"), ct);
            foreach (var e in r.GetProperty("entries").EnumerateArray())
                if (e.GetProperty("type").GetString() == type && string.Equals(e.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase)) return e.GetProperty("id").GetString();
            if (offset + 1000 >= r.GetProperty("total_count").GetInt32()) return null;
        }
    }
    async Task<string?> Parent(bool create, CancellationToken ct)
    {
        var id = "0";
        foreach (var part in Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = await Find(id, part, "folder", ct); var parent = id;
            if (next is null && !create) return null;
            id = next ?? (await SendJson(() => Req(HttpMethod.Post, Api + "folders", new { name = part, parent = new { id = parent } }), ct)).GetProperty("id").GetString()!;
        }
        return id;
    }
    async Task<string?> FileId(string name, CancellationToken ct) => await Parent(false, ct) is { } parent ? await Find(parent, name, "file", ct) : null;
    public override async Task Upload(string localFile, string name, CancellationToken ct)
    {
        var parent = (await Parent(true, ct))!;
        await Delete(name, ct);
        await using var f = File.OpenRead(localFile);
        if (f.Length < 20_000_000) // Box only opens upload sessions for files of 20 MB and more.
        {
            var all = await ReadChunk(f, 20_000_000, ct);
            using var small = await Send(() =>
            {
                var form = new MultipartFormDataContent { { new StringContent(Json.Write(new { name, parent = new { id = parent } })), "attributes" }, { Bytes(all), "file", name } };
                var r = new HttpRequestMessage(HttpMethod.Post, UploadApi + "content") { Content = form };
                form.Headers.TryAddWithoutValidation("Content-MD5", Convert.ToHexString(SHA1.HashData(all)).ToLowerInvariant()); // Box expects SHA-1 in this header.
                return r;
            }, ct);
            return;
        }
        var session = await SendJson(() => Req(HttpMethod.Post, UploadApi + "upload_sessions", new { folder_id = parent, file_size = f.Length, file_name = name }), ct);
        var url = UploadApi + "upload_sessions/" + session.GetProperty("id").GetString(); int size = session.GetProperty("part_size").GetInt32();
        var parts = new List<JsonElement>(); using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        while (f.Position < f.Length)
        {
            long from = f.Position; var chunk = await ReadChunk(f, size, ct); sha.AppendData(chunk);
            var part = await SendJson(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Put, url) { Content = Bytes(chunk, $"bytes {from}-{from + chunk.Length - 1}/{f.Length}") };
                r.Headers.TryAddWithoutValidation("Digest", "sha=" + Convert.ToBase64String(SHA1.HashData(chunk)));
                return r;
            }, ct);
            parts.Add(part.GetProperty("part"));
        }
        var digest = "sha=" + Convert.ToBase64String(sha.GetHashAndReset());
        for (int i = 0; i < 60; i++)
        {
            using var r = await Send(() => { var c = Req(HttpMethod.Post, url + "/commit", new { parts }); c.Headers.TryAddWithoutValidation("Digest", digest); return c; }, ct);
            if (r.StatusCode != HttpStatusCode.Accepted) return; // 202 means Box is still joining the parts.
            await Task.Delay(r.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2), ct);
        }
        throw new IOException("Box did not finish joining the uploaded parts.");
    }
    public override async Task Download(string name, string localFile, CancellationToken ct)
    {
        var id = await FileId(name, ct) ?? throw new FileNotFoundException($"{name} is not in Box.");
        using var r = await Send(() => Req(HttpMethod.Get, $"{Api}files/{id}/content"), ct); await Save(r, localFile, ct);
    }
    public override async Task Delete(string name, CancellationToken ct)
    { if (await FileId(name, ct) is { } id) { using var r = await Send(() => Req(HttpMethod.Delete, $"{Api}files/{id}"), ct, true, HttpStatusCode.NotFound); } }
}

public class YandexStorage(Destination d, Action<Destination> p) : CloudDrive(d, p)
{
    const string Api = "https://cloud-api.yandex.net/v1/disk/resources";
    string Q(string name) => "path=" + Uri.EscapeDataString("disk:/" + Storage.Prefix(D) + name);
    public override async Task Upload(string localFile, string name, CancellationToken ct)
    {
        var path = "disk:/";
        foreach (var part in Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += part; var here = path;
            using var made = await Send(() => Req(HttpMethod.Put, $"{Api}?path={Uri.EscapeDataString(here)}"), ct, true, HttpStatusCode.Conflict); // 409: it exists.
            path += "/";
        }
        var link = (await SendJson(() => Req(HttpMethod.Get, $"{Api}/upload?overwrite=true&{Q(name)}"), ct)).GetProperty("href").GetString()!;
        using var r = await Send(() => new(HttpMethod.Put, link) { Content = new StreamContent(File.OpenRead(localFile)) }, ct, auth: false);
    }
    public override async Task Download(string name, string localFile, CancellationToken ct)
    {
        var link = (await SendJson(() => Req(HttpMethod.Get, $"{Api}/download?{Q(name)}"), ct)).GetProperty("href").GetString()!;
        using var r = await Send(() => Req(HttpMethod.Get, link), ct, auth: false); await Save(r, localFile, ct);
    }
    public override async Task Delete(string name, CancellationToken ct)
    { using var r = await Send(() => Req(HttpMethod.Delete, $"{Api}?permanently=true&{Q(name)}"), ct, true, HttpStatusCode.NotFound); }
}
