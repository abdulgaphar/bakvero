// Drives the real desktop screens against a running service, by clicking and typing, and saves a picture of each.
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DbBackup.App;

string shots = args[0]; Directory.CreateDirectory(shots); int exit = 0;
AppBuilder.Configure<App>().UseSkia().UseHeadless(new() { UseHeadlessDrawing = false }).WithInterFont().SetupWithoutStarting();
var cts = new CancellationTokenSource();
_ = Run(); Dispatcher.UIThread.MainLoop(cts.Token);
return exit;

async Task Run()
{
    try { await (args[1] == "empty" ? Empty() : Full()); Console.WriteLine("PASS desktop " + args[1]); }
    catch (Exception e) { Shot("failure"); Console.WriteLine("FAIL desktop: " + e); exit = 1; }
    cts.Cancel();
}

async Task Empty()
{
    new MainWindow().Show(); await Text("Set up your first backup"); Shot("01-welcome");
    await Click("MySQL or MariaDB"); await Text("Add MySQL or MariaDB"); Fill("Host", "127.0.0.1"); Fill("User", "bk"); Fill("Password", "wrong");
    await Click("Test"); await Text("Access denied"); Fill("Password", "p\"a\\ss w"); await Click("Test"); await Text("It works."); Shot("02-add-source"); await Click("Save"); await Text("MySQL or MariaDB saved.");
    await Click("Storage"); await Text("Add: cloud storage"); Shot("03-storage-gallery"); await Click("Local folder"); Fill("Folder", "/tmp/t/desk"); await Click("Save"); await Text("Local folder saved.");
    await Click("Alerts"); await Text("Downtime alerts"); Shot("04-alerts");
    await Click("Backup jobs"); await Click("New job"); await Text("What to back up"); Fill("Job name", "Shop nightly"); Tick("All databases, including ones added later", false); await Text("Choose the databases"); Tick("shop", true);
    await Click("Nightly full, hourly incremental"); Tick("Encrypt backups with AES-256", true); Fill("Encryption password", "secret"); await Task.Delay(300); Shot("05-new-job"); await Click("Save job"); await Text("Shop nightly saved.");
    await Text("AES-256"); await Menu("Run now", "Full backup"); await Text("Succeeded", 20); Shot("06-run-log"); await Click("Close");
    await Menu("Run now", "Incremental backup"); await Text("stored", 20); await Text("Succeeded", 20); await Click("Close");
    await Click("Restore"); await Text("Restore newest backup"); await Click("Restore newest backup"); await Text("Email codes are not set up"); await Click("Set up email codes"); await Text("Send codes to");
    Fill("SMTP server", "127.0.0.1"); Fill("Port", Environment.GetEnvironmentVariable("TEST_MAIL_PORT")!); Find<ComboBox>("Security").SelectedIndex = 2; Fill("From", "bakvero@example.com"); Fill("Send codes to", "owner@example.com"); Shot("20-email-codes");
    await Click("Send a code to this address"); await Text("Check your email"); Fill("Code", "abc"); await Click("Confirm"); await Text("Enter the six digits"); Fill("Code", Mailed()); await Click("Confirm"); await Text("Save your recovery codes"); Shot("21-recovery"); await Click("I saved them"); await Text("Codes are on");
    await Click("Web access"); await Text("Web access is off"); Fill("Password", "a-long-password"); Fill("Repeat the password", "another-password"); await Click("Turn on web access"); await Text("The two passwords are different."); Fill("Repeat the password", "a-long-password"); await Click("Turn on web access"); await Text("Address on this computer"); await Task.Delay(300); Shot("22-web-access");
    await Click("Restore"); await Text("Restore newest backup"); await Click("Restore newest backup"); await Text("Uses 2 backups, in this order"); Shot("07-restore"); Fill("Name of the copy", "shop_copy");
    await Click("Continue"); await Text("We sent a code to o***@example.com"); Shot("23-restore-code"); Fill("Code", "000000"); await Click("Restore", last: true); await Text("That code is wrong."); Fill("Code", Mailed()); await Click("Restore", last: true); await Text("Restore finished", 20); await Click("Close");
    await Click("Edit", from: "Backup jobs"); await Text("Edit Shop nightly"); Check(Find<TextBox>("Encryption password").Text == "********", "the stored password is masked");
}

async Task Full()
{
    var w = new MainWindow(); w.Show(); await Text("Databases protected"); await Task.Delay(300); Shot("10-overview");
    foreach (var (nav, text, shot) in new[] { ("Backup jobs", "Next run", "11-jobs"), ("Restore", "Newest backup", "12-restore"), ("History", "All results", "13-history"), ("Sources", "Add: databases", "14-sources"), ("Storage", "Add: file servers", "15-storage"), ("Settings", "API key", "16-settings") }) { await Click(nav); await Text(text); await Task.Delay(300); Shot(shot); }
    await Click("Backup jobs"); await Text("Log shipping"); await Click("Edit"); await Text("Schedule"); await Task.Delay(500); Shot("17-edit-job");
    w.Width = 1120; w.Height = 620; await Click("Overview"); await Text("Databases protected"); await Task.Delay(300); Shot("18-small-window");
}

string Mailed() => System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Environment.GetEnvironmentVariable("TEST_MAIL")!), @"Bakvero code: (\d{6})").Groups[1].Value;
IEnumerable<Control> All() => MainWindow.Instance.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible);
T Find<T>(string name, bool last = false) where T : Control { var m = All().OfType<T>().Where(c => AutomationProperties.GetName(c) == name).ToList(); return (last ? m.LastOrDefault() : m.FirstOrDefault()) ?? throw new Exception($"no {typeof(T).Name} named \"{name}\""); }
void Fill(string name, string value) => Find<TextBox>(name).Text = value;
void Tick(string name, bool on) => Find<CheckBox>(name).IsChecked = on;
void Check(bool ok, string what) { if (!ok) throw new Exception("not true: " + what); }
async Task Click(string name, bool last = false, string? from = null)
{
    if (from != null) { await Click(from); await Task.Delay(600); }
    Button? b = null; for (int i = 0; i < 50 && (b is null || !b.IsEffectivelyEnabled); i++) { await Task.Delay(60); try { b = Find<Button>(name, last); } catch (Exception) when (i < 49) { } }
    b!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(150);
}
async Task Menu(string button, string item) { var b = Find<Button>(button); ((MenuFlyout)b.Flyout!).Items.OfType<MenuItem>().First(m => (string?)m.Header == item).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); await Task.Delay(400); }
async Task Text(string text, int seconds = 10)
{
    for (int i = 0; i < seconds * 10; i++) { if (All().OfType<TextBlock>().Any(t => t.Text?.Contains(text) == true)) return; await Task.Delay(100); }
    throw new Exception($"\"{text}\" never appeared. On screen: " + string.Join(" | ", All().OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)).TakeLast(40)));
}
void Shot(string name) { MainWindow.Instance.CaptureRenderedFrame()?.Save(Path.Combine(shots, name + ".png")); }
