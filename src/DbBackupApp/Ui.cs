using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace DbBackup.App;

/// <summary>A choice in a drop-down: the stored value and what the user reads.</summary>
public record Choice(string Value, string Label) { public override string ToString() => Label; }

/// <summary>Small builders that keep the screens readable.</summary>
public static class Ui
{
    public static IBrush Brush(string key) => key.StartsWith('#') ? SolidColorBrush.Parse(key) : (IBrush)Application.Current!.FindResource(key)!;

    public static TextBlock T(string text, string classes = "", bool wrap = true)
    {
        var t = new TextBlock { Text = text, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        t.Classes.AddRange(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return t;
    }
    public static StackPanel Col(double gap, params Control?[] kids) => Fill(new StackPanel { Spacing = gap }, kids);
    public static StackPanel Row(double gap, params Control?[] kids) => Fill(new StackPanel { Spacing = gap, Orientation = Orientation.Horizontal }, kids);
    static StackPanel Fill(StackPanel p, Control?[] kids) { foreach (var k in kids) if (k != null) p.Children.Add(k); return p; }
    public static WrapPanel Wrap(IEnumerable<Control> kids) { var p = new WrapPanel(); p.Children.AddRange(kids); return p; }

    /// <summary>A grid with one row. Columns use grid syntax, such as "Auto,*,120".</summary>
    public static Grid Line(string columns, double gap, params Control?[] kids)
    {
        var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse(columns), ColumnSpacing = gap };
        for (int i = 0; i < kids.Length; i++) if (kids[i] is { } k)
        {
            if (k is StackPanel && k.VerticalAlignment == VerticalAlignment.Stretch) k.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(k, i); g.Children.Add(k);
        }
        return g;
    }
    public static Border Card(Control child, double pad = 18) { var b = new Border { Child = child, Padding = new(pad), ClipToBounds = true }; b.Classes.Add("card"); return b; }
    /// <summary>A card whose children are separated by hairlines.</summary>
    public static Border ListCard(IEnumerable<Control> rows)
    {
        var p = new StackPanel(); bool first = true;
        foreach (var r in rows) { p.Children.Add(new Border { Child = r, BorderBrush = Brush("Line"), BorderThickness = new(0, first ? 0 : 1, 0, 0) }); first = false; }
        return Card(p, 0);
    }

    public static Button Btn(string text, Func<Task> click, string classes = "", string? icon = null)
    {
        var b = new Button { Content = icon is null ? text : Row(7, Icon(icon, 15), T(text)) };
        AutomationProperties.SetName(b, text);
        b.Classes.AddRange(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (icon != null && classes.Contains("main")) ((Avalonia.Controls.Shapes.Path)((StackPanel)b.Content).Children[0]).Stroke = Brushes.White;
        b.Click += async (_, _) => { b.IsEnabled = false; try { await MainWindow.Instance.Guard(click); } finally { b.IsEnabled = true; } };
        return b;
    }
    public static Button Btn(string text, Action click, string classes = "", string? icon = null) => Btn(text, () => { click(); return Task.CompletedTask; }, classes, icon);

    public static Control Field(string label, Control input, string hint = "")
    {
        AutomationProperties.SetName(input, label);
        return Col(5, T(label, "b"), input, hint == "" ? null : T(hint, "dim small"));
    }
    public static TextBox Text(string value = "", string placeholder = "", bool secret = false, int lines = 1) => new()
    {
        Text = value, PlaceholderText = placeholder, PasswordChar = secret ? '●' : default, AcceptsReturn = lines > 1,
        MinHeight = lines > 1 ? lines * 20 + 14 : 34, VerticalContentAlignment = lines > 1 ? VerticalAlignment.Top : VerticalAlignment.Center,
    };
    public static CheckBox Check(string label, bool on) { var c = new CheckBox { Content = T(label), IsChecked = on }; AutomationProperties.SetName(c, label); return c; }
    public static ToggleSwitch Toggle(string label, bool on) { var c = new ToggleSwitch { IsChecked = on, OnContent = null, OffContent = null, Padding = new(0) }; AutomationProperties.SetName(c, label); return c; }
    public static ComboBox Pick(IEnumerable<Choice> choices, string? value)
    {
        var list = choices.ToList(); var c = new ComboBox { ItemsSource = list };
        c.SelectedItem = list.FirstOrDefault(x => x.Value == value) ?? list.FirstOrDefault();
        return c;
    }
    public static string Value(this ComboBox c) => (c.SelectedItem as Choice)?.Value ?? "";
    public static NumericUpDown Number(int value, int min = 0, int max = 9999) => new() { Value = value, Minimum = min, Maximum = max, Increment = 1, FormatString = "0", Width = 120, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new(6) };

    static readonly Dictionary<string, string> Icons = new()
    {
        ["overview"] = "M4,13 H10 V4 H4 Z M14,20 H20 V11 H14 Z M4,20 H10 V17 H4 Z M14,7 H20 V4 H14 Z",
        ["jobs"] = "M12,3 A9,9 0 1 1 11.99,3 M12,7 V12 L15.5,14",
        ["restore"] = "M4,5 V10 H9 M4.6,10 A8,8 0 1 1 5,16",
        ["history"] = "M5,6 H19 M5,12 H19 M5,18 H13",
        ["database"] = "M5,6 A7,3 0 1 0 19,6 A7,3 0 1 0 5,6 M5,6 V18 A7,3 0 0 0 19,18 V6 M5,12 A7,3 0 0 0 19,12",
        ["storage"] = "M4,5 H20 V11 H4 Z M4,13 H20 V19 H4 Z M7.5,8 H7.6 M7.5,16 H7.6",
        ["globe"] = "M12,3 A9,9 0 1 1 12,21 A9,9 0 1 1 12,3 M3,12 H21 M12,3 C7.5,7.5 7.5,16.5 12,21 M12,3 C16.5,7.5 16.5,16.5 12,21",
        ["bell"] = "M6,16 V11 A6,6 0 0 1 18,11 V16 L20,18 H4 Z M10,21 H14",
        ["settings"] = "M4,7 H14 M18,7 H20 M4,17 H6 M10,17 H20 M14,7 A2,2 0 1 0 18,7 A2,2 0 1 0 14,7 M6,17 A2,2 0 1 0 10,17 A2,2 0 1 0 6,17",
        ["folder"] = "M3,6 H9 L11,8.5 H21 V19 H3 Z",
        ["network"] = "M9,3 H15 V8 H9 Z M3,16 H9 V21 H3 Z M15,16 H21 V21 H15 Z M12,8 V12 M6,16 V12 H18 V16",
        ["transfer"] = "M7,4 V18 M3.5,14.5 L7,18 L10.5,14.5 M17,20 V6 M13.5,9.5 L17,6 L20.5,9.5",
        ["cloud"] = "M7,19 A4.5,4.5 0 0 1 6.5,10 A6,6 0 0 1 18,9.5 A4.8,4.8 0 0 1 17.5,19 Z",
        ["bucket"] = "M4,6 H20 L18,20 H6 Z M4,6 A8,2 0 0 1 20,6",
        ["lock"] = "M6,11 H18 V20 H6 Z M8.5,11 V8 A3.5,3.5 0 0 1 15.5,8 V11",
        ["mail"] = "M3,6 H21 V18 H3 Z M3,7 L12,13 L21,7",
        ["chat"] = "M4,5 H20 V16 H11 L7,20 V16 H4 Z",
        ["hook"] = "M9,8 L4,12 L9,16 M15,8 L20,12 L15,16",
        ["play"] = "M7,4 L19,12 L7,20 Z",
        ["plus"] = "M12,5 V19 M5,12 H19",
        ["server"] = "M4,4 H20 V10 H4 Z M4,14 H20 V20 H4 Z M8,7 H8.1 M8,17 H8.1",
        ["ship"] = "M3,8 H9 M3,12 H9 M3,16 H9 M9,12 H16 M13,9 L16,12 L13,15 M18,6 H21 V18 H18",
        ["check"] = "M5,12.5 L10,17.5 L19.5,7",
        ["close"] = "M6,6 L18,18 M18,6 L6,18",
    };
    public static Avalonia.Controls.Shapes.Path Icon(string name, double size = 18, string brush = "") => new()
    {
        Data = Geometry.Parse(Icons[name]), Stroke = brush == "" ? Brush("Ink") : Brush(brush), StrokeThickness = 1.7 * 24 / Math.Max(size, 16) * size / 24, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        Width = size, Height = size, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
    };
    /// <summary>An icon on a tinted square.</summary>
    public static Border Badge(string icon, string color, double size = 38) => new()
    {
        Width = size, Height = size, CornerRadius = new(8), VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.Parse(color), 0.13), Child = Icon(icon, size * 0.5, color),
    };
    public static Border Chip(string text, string fore = "Accent", string back = "Tint") => new() { Background = Brush(back), CornerRadius = new(4), Padding = new(7, 2), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Child = new TextBlock { Text = text, FontSize = 12, Foreground = Brush(fore) } };

    public static string Size(long n) { string[] u = ["B", "KB", "MB", "GB", "TB"]; double v = n; int i = 0; while (v >= 1024 && i < 4) { v /= 1024; i++; } return $"{v.ToString(i == 0 || v >= 100 ? "0" : "0.0")} {u[i]}"; }
    public static string When(DateTime? utc)
    {
        if (utc is not { } t) return "";
        var l = DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime(); int days = (l.Date - DateTime.Today).Days;
        return days switch { 0 => $"Today, {l:t}", 1 => $"Tomorrow, {l:t}", -1 => $"Yesterday, {l:t}", _ => $"{l:d MMM yyyy}, {l:t}" };
    }
    /// <summary>The same, for use inside a sentence.</summary>
    public static string WhenIn(DateTime? utc) { var s = When(utc); return s.StartsWith("To") || s.StartsWith("Ye") ? char.ToLower(s[0]) + s[1..] : s; }
    public static T Top<T>(T c) where T : Control { c.VerticalAlignment = VerticalAlignment.Top; return c; }
    public static string TypeName(BackupType t) => t switch { BackupType.Full => "Full", BackupType.Differential => "Differential", BackupType.Log => "Transaction log", _ => "Incremental" };
    public static (string Text, string Class) Status(RunStatus s) => s switch
    { RunStatus.Success => ("Succeeded", "good"), RunStatus.Partial => ("Finished with problems", "warn"), RunStatus.Failed => ("Failed", "bad"), RunStatus.Skipped => ("Skipped", "warn"), _ => ("Running", "dim") };
}
