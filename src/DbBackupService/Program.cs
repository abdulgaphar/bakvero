using DbBackup;
using Microsoft.Extensions.Hosting.WindowsServices;

var dataDir = Environment.GetEnvironmentVariable("DBBACKUP_DATA") ?? Path.Combine(
    Environment.GetFolderPath(OperatingSystem.IsWindows() ? Environment.SpecialFolder.CommonApplicationData : Environment.SpecialFolder.LocalApplicationData), "DbBackupService");
var url = Environment.GetEnvironmentVariable("DBBACKUP_URL") ?? "http://localhost:8750";

switch (args.FirstOrDefault())
{
    case "decrypt" when args.Length == 3:
        Console.Error.Write("Password: ");
        try { await FileCrypto.Decrypt(args[1], args[2], Console.ReadLine() ?? "", default); Console.Error.WriteLine("Done."); return 0; }
        catch (UserError e) { Console.Error.WriteLine(e.Message); return 1; }
    case "watchdog":
        return await DbBackup.Monitor.Watchdog(new Store(dataDir), url);
    case null: break;
    default:
        Console.Error.WriteLine("Commands: decrypt <backup.aes> <output.zip> | watchdog. With no command, the service runs.");
        return 2;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(o => o.ServiceName = "DbBackupService");
const string channel = "DbBackupService";
var address = new Uri(url);
builder.WebHost.ConfigureKestrel(k =>
{
    // The desktop app talks over a named pipe that only administrators and SYSTEM can open, so it needs no password.
    if (OperatingSystem.IsWindows()) k.ListenNamedPipe(channel, Mark);
    else { var socket = Path.Combine(dataDir, "service.sock"); File.Delete(socket); k.ListenUnixSocket(socket, Mark); }
    // The web port serves the health check, cloud sign-ins, the API with a key and, when turned on, the browser console.
    if (address.Host == "localhost") k.ListenLocalhost(address.Port);
    else k.Listen(System.Net.IPAddress.Parse(address.Host), address.Port);
});
if (OperatingSystem.IsWindows()) SecurePipe(builder.WebHost);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o => { foreach (var c in Json.Options.Converters) o.SerializerOptions.Converters.Add(c); });
var store = new Store(dataDir);
builder.Services.AddSingleton(store).AddSingleton<EmailCodes>();
builder.Services.AddSingleton<JobRunner>().AddHostedService(s => s.GetRequiredService<JobRunner>());
builder.Services.AddHostedService<Scheduler>().AddHostedService<DbBackup.Monitor>();
builder.Services.AddSingleton<Updater>().AddHostedService(s => s.GetRequiredService<Updater>());
var app = builder.Build();
Api.Map(app, store, $"http://localhost:{address.Port}/oauth/callback");
app.Run();
return 0;

static void Mark(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions o) => o.Use(next => connection =>
{
    connection.Items[Api.LocalChannel] = true;
    return next(connection);
});

#pragma warning disable CA1416 // Only called on Windows. The check does not see through the lambda.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void SecurePipe(IWebHostBuilder host) => host.UseNamedPipes(o =>
{
    var security = new System.IO.Pipes.PipeSecurity();
    foreach (var who in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
        security.AddAccessRule(new(new System.Security.Principal.SecurityIdentifier(who, null), System.IO.Pipes.PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
    o.CurrentUserOnly = false;
    o.PipeSecurity = security;
});
