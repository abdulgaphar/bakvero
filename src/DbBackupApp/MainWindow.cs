using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using static DbBackup.App.Ui;

namespace DbBackup.App;

/// <summary>One screen. Load fetches data and returns the content.</summary>
public abstract class Page
{
    protected static MainWindow Window => MainWindow.Instance;
    protected static Client Api => MainWindow.Instance.Api;
    public abstract Task<Control> Load();
    /// <summary>True when the screen shows live data and may be redrawn every few seconds.</summary>
    public virtual bool Live => false;
}

public class MainWindow : Window
{
    public static MainWindow Instance { get; private set; } = null!;
    public Client Api { get; } = new();

    readonly ContentControl _content = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    readonly ScrollViewer _scroll;
    readonly Panel _overlay = new() { IsVisible = false };
    readonly Border _toast = new() { IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(24), Padding = new(16, 11), CornerRadius = new(8), MaxWidth = 720 };
    readonly DispatcherTimer _toastTimer = new(), _live = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly StackPanel _nav = new() { Spacing = 2 };
    readonly ContentControl _state = new();
    Page _page = new OverviewPage();
    int _load;

    static readonly (string Title, string Icon, Func<Page> Page, string Group)[] Menu =
    [
        ("Overview", "overview", () => new OverviewPage(), ""), ("Backup jobs", "jobs", () => new JobsPage(), ""), ("Restore", "restore", () => new RestorePage(), ""), ("History", "history", () => new HistoryPage(), ""),
        ("Sources", "database", () => new ItemsPage<Connection>(), "Set up"), ("Storage", "storage", () => new ItemsPage<Destination>(), ""), ("Alerts", "bell", () => new ItemsPage<Notifier>(), ""), ("Email codes", "mail", () => new EmailCodesPage(), ""), ("Web access", "globe", () => new WebAccessPage(), ""), ("Settings", "settings", () => new SettingsPage(), ""),
    ];

    public MainWindow()
    {
        Instance = this;
        Title = "Bakvero"; Width = 1280; Height = 820; MinWidth = 1120; MinHeight = 620; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        using (var icon = AssetLoader.Open(new("avares://Bakvero/app.ico"))) Icon = new(icon);
        foreach (var m in Menu)
        {
            if (m.Group != "") _nav.Children.Add(new TextBlock { Text = m.Group, Foreground = Brush("#8FABA3"), FontSize = 12, Margin = new(12, 18, 0, 4) });
            var b = Btn(m.Title, () => Go(m.Page()), "nav"); b.Content = Row(11, Icon(m.Icon, 18, "#A9C8BE"), new TextBlock { Text = m.Title, VerticalAlignment = VerticalAlignment.Center }); b.Tag = m.Page().GetType();
            _nav.Children.Add(b);
        }
        var brand = Row(10, Badge("database", "#8FE3C4", 34), new TextBlock { Text = "Bakvero", Foreground = Brushes.White, FontWeight = FontWeight.SemiBold, FontSize = 15.5, VerticalAlignment = VerticalAlignment.Center });
        brand.Margin = new(8, 4, 0, 22);
        var side = new DockPanel { Margin = new(12, 16) };
        DockPanel.SetDock(brand, Dock.Top); DockPanel.SetDock(_state, Dock.Bottom);
        side.Children.Add(brand); side.Children.Add(_state); side.Children.Add(_nav);
        _scroll = new ScrollViewer { Content = _content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var body = Line("226,*", 0, new Border { Background = Brush("Side"), Child = side }, _scroll);
        Content = new Panel { Children = { body, _overlay, _toast } };
        _toastTimer.Tick += (_, _) => { _toast.IsVisible = false; _toastTimer.Stop(); };
        _live.Tick += async (_, _) => { if (_page.Live && !_overlay.IsVisible) await Draw(true); };
        Opened += async (_, _) => { _live.Start(); await Draw(false); };
        Closed += (_, _) => _live.Stop();
    }

    public async void Go(Page page)
    {
        _page = page; _scroll.Offset = default;
        foreach (var b in _nav.Children.OfType<Button>()) b.Classes.Set("on", (Type?)b.Tag == page.GetType() || page is JobEditor && (Type?)b.Tag == typeof(JobsPage));
        await Draw(false);
    }
    public Task Refresh() => Draw(true);

    async Task Draw(bool quiet)
    {
        int id = ++_load; var page = _page;
        try
        {
            var content = await page.Load();
            if (id != _load) return;
            content.Margin = new(32, 26, 32, 40); content.MaxWidth = 1180; content.HorizontalAlignment = HorizontalAlignment.Stretch;
            _content.Content = content;
            SetState(true);
            if (_nav.Children.OfType<Button>().All(b => !b.Classes.Contains("on"))) ((Button)_nav.Children[0]).Classes.Add("on");
        }
        catch (ServiceDown)
        {
            if (id != _load) return;
            SetState(false);
            _content.Content = new Border { Margin = new(0, 150, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Child = Col(14, T("The backup service is not running", "h1"),
                T("Scheduled backups are paused until it starts.", "dim"), Row(10, Btn("Start service", StartService, "main", "play"), Btn("Try again", Refresh))) };
        }
        catch (Exception e) when (e is UserError or System.Text.Json.JsonException) { if (!quiet) Say(e.Message, true); }
    }

    void SetState(bool up) => _state.Content = Row(9, new Border { Width = 9, Height = 9, CornerRadius = new(5), Background = Brush(up ? "#4FC79B" : "#E87468"), Margin = new(12, 0, 0, 0) },
        new TextBlock { Text = up ? "Service running" : "Service stopped", Foreground = Brush("#C5D6D0"), VerticalAlignment = VerticalAlignment.Center });

    async Task StartService()
    {
        if (!OperatingSystem.IsWindows()) throw new UserError("Start the service by hand on this system.");
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "sc.exe"), "start DbBackupService") { UseShellExecute = false, CreateNoWindow = true })!;
        await p.WaitForExitAsync();
        if (p.ExitCode is not (0 or 1056)) throw new UserError($"Windows could not start the service (error {p.ExitCode}). Run the setup program again to repair it.");
        await Task.Delay(2500);
        await Refresh();
    }

    /// <summary>Runs an action and shows its error, if any.</summary>
    public async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) when (e is UserError or ServiceDown or IOException or TaskCanceledException) { Say(e is TaskCanceledException ? "The service took too long to answer." : e.Message, true); }
    }

    public void Say(string text, bool error = false)
    {
        _toast.Background = Brush(error ? "#8E2A20" : "#16211F");
        _toast.Child = new TextBlock { Text = text, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
        _toast.IsVisible = true; _toastTimer.Interval = TimeSpan.FromSeconds(error ? 9 : 4); _toastTimer.Stop(); _toastTimer.Start();
    }

    /// <summary>Opens a panel at the right side, for a form or details.</summary>
    public void Sheet(string title, Control body, params Control?[] actions)
    {
        var close = Btn("Close", CloseSheet, "quiet"); close.Content = Icon("close", 16);
        var head = Line("*,Auto", 10, T(title, "h1"), close); head.Margin = new(26, 22, 18, 14);
        var foot = Row(10, actions); foot.HorizontalAlignment = HorizontalAlignment.Right;
        var footBar = new Border { Child = foot, Padding = new(26, 14), BorderBrush = Brush("Line"), BorderThickness = new(0, 1, 0, 0), IsVisible = actions.Length > 0 };
        body.Margin = new(26, 4, 26, 26);
        var dock = new DockPanel(); DockPanel.SetDock(head, Dock.Top); DockPanel.SetDock(footBar, Dock.Bottom);
        dock.Children.Add(head); dock.Children.Add(footBar); dock.Children.Add(new ScrollViewer { Content = body });
        var shade = new Border { Background = new SolidColorBrush(Colors.Black, 0.38) }; shade.PointerPressed += (_, _) => CloseSheet();
        _overlay.Children.Clear();
        _overlay.Children.Add(shade);
        _overlay.Children.Add(new Border { Width = 520, HorizontalAlignment = HorizontalAlignment.Right, Background = Brushes.White, Child = dock });
        _overlay.IsVisible = true;
    }
    public void CloseSheet() { _overlay.IsVisible = false; _overlay.Children.Clear(); }
    public bool SheetOpen => _overlay.IsVisible;

    public void Confirm(string question, string text, string verb, Func<Task> yes) =>
        Sheet(question, T(text), Btn("Cancel", CloseSheet), Btn(verb, async () => { await yes(); CloseSheet(); await Refresh(); }, "danger"));

    public async Task<string?> PickFolder()
    {
        var f = await StorageProvider.OpenFolderPickerAsync(new() { AllowMultiple = false });
        return f.Count == 0 ? null : f[0].Path.LocalPath;
    }
    public async Task<IEnumerable<string>> PickFiles() => (await StorageProvider.OpenFilePickerAsync(new() { AllowMultiple = true })).Select(f => f.Path.LocalPath);

    public static void OpenBrowser(string url)
    {
        // Going through Explorer opens the browser without this app's administrator rights.
        if (OperatingSystem.IsWindows()) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{url}\"") { UseShellExecute = false });
        else System.Diagnostics.Process.Start("xdg-open", url);
    }
}
