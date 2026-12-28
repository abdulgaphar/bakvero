using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static DbBackup.App.Ui;

namespace DbBackup.App;

public class OverviewPage : Page
{
    public override bool Live => true;

    public override async Task<Control> Load()
    {
        var o = await Api.Get<Overview>("overview");
        var sources = await Api.Get<List<Connection>>("connections"); var storage = await Api.Get<List<Destination>>("destinations");
        if (o.Jobs.Count == 0) return Welcome(sources, storage);

        var trouble = o.Jobs.Where(j => j.Last is { Status: RunStatus.Failed or RunStatus.Partial }).ToList(); var down = o.Servers.Where(s => s.DownSinceUtc != null).ToList();
        bool ok = trouble.Count == 0 && down.Count == 0; bool ran = o.Jobs.Any(j => j.Last != null);
        var headline = !ran ? "Ready for the first backup" : ok ? "Your backups are healthy" : down.Count > 0 ? (down.Count == 1 ? $"{down[0].Name} is not reachable" : $"{down.Count} servers are not reachable") : trouble.Count == 1 ? $"{trouble[0].Job.Name} needs attention" : $"{trouble.Count} jobs need attention";
        var next = o.Jobs.Where(j => j.NextUtc != null).MinBy(j => j.NextUtc);

        var hero = Card(Line("Auto,*,Auto", 16, Badge(ok ? "check" : "bell", ok ? "#1E7F54" : "#B93A2E", 48),
            Col(3, T(headline, "h2"), T(next is null ? "No job is scheduled." : $"Next backup: {next.Job.Name}, {WhenIn(next.NextUtc)}", "dim")),
            Btn("New job", () => Window.Go(new JobEditor(null)), "main", "plus")), 20);
        var stats = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,*,*,*"), ColumnSpacing = 14 };
        int i = 0;
        foreach (var (value, label) in new[] { (o.Databases.ToString(), "Databases protected"), (o.Backups.ToString("N0"), "Restore points"), (Size(o.StoredBytes), "Stored in all places"), ($"{o.Servers.Count(s => s.Monitored)} of {o.Servers.Count}", "Servers watched") })
        { var c = Card(Col(2, T(value, "big"), T(label, "dim")), 16); Grid.SetColumn(c, i++); stats.Children.Add(c); }

        var jobs = o.Jobs.Select(j => (Control)Pad(Line("Auto,*,160,250,Auto", 16, SourceBadge(sources.FirstOrDefault(s => s.Id == j.Job.ConnectionId)),
            Col(2, T(j.Job.Name, "b", false), T(j.Job.Enabled ? JobsPage.Plan(j.Job) : "Paused", "dim small", false)),
            Col(2, j.Last is { } l ? T(Status(l.Status).Text, Status(l.Status).Class + " b") : T("Not run yet", "dim"), T(When(j.Last?.StartedUtc), "dim small")),
            Strip(j.Days), JobsPage.RunButton(j.Job, sources.FirstOrDefault(s => s.Id == j.Job.ConnectionId)))));
        var servers = o.Servers.Select(s => (Control)Pad(Line("Auto,*,Auto", 12, new Border { Width = 9, Height = 9, CornerRadius = new(5), Background = Brush(!s.Monitored ? "#B7C3BF" : s.DownSinceUtc != null ? "#D24B3E" : "#2E9E6B"), VerticalAlignment = VerticalAlignment.Center },
            T(s.Name, "", false), T(!s.Monitored ? "Not watched" : s.DownSinceUtc != null ? "Down since " + WhenIn(s.DownSinceUtc) : "Online", s.DownSinceUtc != null ? "bad" : "dim")))).ToList();
        var places = storage.Select(d => (Control)Pad(Line("Auto,*,Auto", 12, Icon(Catalog.For(d).Icon, 17, "Dim"), T(d.Name, "", false), T(Size(o.BytesByDestination.GetValueOrDefault(d.Id)), "dim"))));
        var lower = Line("*,*", 18, Top(Col(10, T("Database servers", "h2"), servers.Count == 0 ? Card(T("Only files are backed up.", "dim"), 14) : ListCard(servers))), Top(Col(10, T("Storage used", "h2"), ListCard(places))));
        return Col(20, T("Overview", "h1"), hero, stats, Col(10, Line("*,Auto", 10, T("Jobs", "h2"), T("Last 14 days", "dim small")), ListCard(jobs)), lower);
    }

    public static Control Pad(Control c) => new Border { Padding = new(16, 12), Child = c };
    public static Control SourceBadge(Connection? c) { var o = c is null ? null : Catalog.For(c); return Badge(o?.Icon ?? "database", o?.Color ?? "#5A6470"); }

    /// <summary>One bar per day, coloured by the worst result of that day.</summary>
    public static Control Strip(List<RunStatus?> days)
    {
        var p = Row(3); p.HorizontalAlignment = HorizontalAlignment.Right;
        for (int i = 0; i < days.Count; i++)
        {
            var date = DateTime.Today.AddDays(i + 1 - days.Count); var text = days[i] is { } s ? Status(s).Text : "No backup";
            var bar = new Border { Width = 13, Height = 26, CornerRadius = new(3), Background = Brush(days[i] switch { RunStatus.Success => "#2E9E6B", RunStatus.Partial => "#E0A030", RunStatus.Failed => "#D24B3E", _ => "#E1E8E5" }) };
            ToolTip.SetTip(bar, $"{date:ddd d MMM}: {text}");
            p.Children.Add(bar);
        }
        return p;
    }

    static Control Welcome(List<Connection> sources, List<Destination> storage)
    {
        Control Step(int n, string title, string text, bool done, Control action) => Pad(Line("Auto,*,Auto", 16, done ? Badge("check", "#1E7F54", 34) : new Border { Width = 34, Height = 34, CornerRadius = new(8), Background = Brush("Tint"), Child = new TextBlock { Text = n.ToString(), Foreground = Brush("Accent"), FontWeight = Avalonia.Media.FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } }, Col(2, T(title, "b"), T(text, "dim")), action));
        return Col(20, T("Set up your first backup", "h1"), ListCard([
                Step(1, "Add a source", "The database server or the files to protect", sources.Count > 0, Btn("Add source", () => Window.Go(new ItemsPage<Connection>()), sources.Count == 0 ? "main" : "")),
                Step(2, "Add storage", "Where the backups go. Two places are safer than one", storage.Count > 0, Btn("Add storage", () => Window.Go(new ItemsPage<Destination>()), sources.Count > 0 && storage.Count == 0 ? "main" : "")),
                Step(3, "Create a job", "What to back up, how often and how long to keep it", false, Btn("New job", () => Window.Go(new JobEditor(null)), sources.Count > 0 && storage.Count > 0 ? "main" : "")),
            ]),
            Col(10, T("What you can back up", "h2"), Wrap(Catalog.Connections.Select(o => (Control)ItemsPage<Connection>.Tile(o)))),
            Col(10, T("Where you can store it", "h2"), Wrap(Catalog.Destinations.Select(o => (Control)ItemsPage<Destination>.Tile(o)))));
    }
}
