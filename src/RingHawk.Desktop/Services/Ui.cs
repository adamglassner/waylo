using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using RingHawk.Core;

namespace RingHawk.Services;

/// <summary>Small building blocks shared by the pages: avatars with presence dots, text, times, buttons.</summary>
public static class Ui
{
    private static readonly string[] Colors = ["#E8833A", "#2BA88A", "#8E6CE0", "#D9566F", "#1A6FD1", "#5A7184", "#B5561A", "#0E7C86"];

    public static string ColorFor(string username)
    {
        int h = 0;
        foreach (char c in username ?? "") h = unchecked(h * 31 + c);
        return Colors[Math.Abs(h % Colors.Length)];
    }

    public static string Initials(string name)
    {
        var parts = (name ?? "?").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        string first = parts[0], last = parts.Length > 1 ? parts[^1] : "";
        return (first[..1] + (last.Length > 0 ? last[..1] : first.Length > 1 ? first[1..2] : "")).ToUpperInvariant();
    }

    public static SolidColorBrush Hex(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    public static string PresenceBrushKey(string presence) => presence switch
    {
        Presence.Available => "Brush.LiveDot",
        Presence.Away => "Brush.Away",
        Presence.Busy => "Brush.Busy",
        _ => "Brush.Offline",
    };

    public static string PresenceText(string presence) => presence switch
    {
        Presence.Available => "Available",
        Presence.Away => "Away",
        Presence.Busy => "Busy",
        Presence.Invisible => "Invisible",
        _ => "Offline",
    };

    /// <summary>A round picture (or colored initials) with an optional presence dot. Loads the picture in the background.</summary>
    public static FrameworkElement Avatar(string username, string displayName, double size, string? presence = null, string ringKey = "Brush.Surface")
    {
        var grid = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Ellipse { Fill = Hex(ColorFor(username)) };
        grid.Children.Add(circle);
        var text = new TextBlock
        {
            Text = Initials(displayName), Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = Math.Round(size * 0.36),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(text);
        if (presence != null)
        {
            double d = Math.Max(9, Math.Round(size * 0.28));
            var dot = new Ellipse
            {
                Width = d, Height = d, StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, -1, -1), ToolTip = PresenceText(presence),
            };
            dot.SetResourceReference(Shape.FillProperty, PresenceBrushKey(presence));
            dot.SetResourceReference(Shape.StrokeProperty, ringKey);
            grid.Children.Add(dot);
        }
        _ = LoadPicture(username, circle, text);
        return grid;
    }

    private static async Task LoadPicture(string username, Ellipse circle, TextBlock initials)
    {
        if (!RingClient.Current.IsSignedIn) return;
        var png = await RingClient.Current.AvatarAsync(username);
        if (png == null) return;
        var img = ImageFrom(png);
        if (img == null) return;
        circle.Fill = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
        initials.Visibility = Visibility.Collapsed;
    }

    public static BitmapImage? ImageFrom(byte[] bytes, int decodeWidth = 0)
    {
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0) img.DecodePixelWidth = decodeWidth;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch { return null; }
    }

    public static TextBlock Text(string text, double size = 13.5, FontWeight? weight = null, string? brushKey = null, bool wrap = false)
    {
        var tb = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (!wrap) tb.TextTrimming = TextTrimming.CharacterEllipsis;
        if (brushKey != null) tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return tb;
    }

    public static TextBlock Muted(string text, double size = 12.5, bool wrap = false) => Text(text, size, null, "Brush.TextMuted", wrap);

    public static TextBlock Icon(string glyph, double size = 16, string? brushKey = null)
    {
        var tb = new TextBlock { Text = glyph, FontSize = size, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        if (brushKey != null) tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return tb;
    }

    public static Button Button(string text, RoutedEventHandler click, string style = "GhostButton", string? glyph = null, string? tooltip = null)
    {
        object content = text;
        if (glyph != null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = glyph, FontSize = 14, Margin = new Thickness(0, 0, text.Length > 0 ? 7 : 0, 0), VerticalAlignment = VerticalAlignment.Center });
            ((TextBlock)sp.Children[0]).SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            if (text.Length > 0) sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            content = sp;
        }
        var b = new Button { Content = content, ToolTip = tooltip };
        b.SetResourceReference(FrameworkElement.StyleProperty, style);
        System.Windows.Automation.AutomationProperties.SetName(b, text.Length > 0 ? text : tooltip ?? "");
        b.Click += click;
        return b;
    }

    public static Button IconButton(string glyph, string tooltip, RoutedEventHandler click, string style = "IconButton")
    {
        var b = new Button { Content = Icon(glyph, 16), ToolTip = tooltip };
        b.SetResourceReference(FrameworkElement.StyleProperty, style);
        System.Windows.Automation.AutomationProperties.SetName(b, tooltip);
        b.Click += click;
        return b;
    }

    public static Border Card(UIElement child, double padding = 20)
    {
        var b = new Border { Child = child, Padding = new Thickness(padding) };
        b.SetResourceReference(FrameworkElement.StyleProperty, "Card");
        return b;
    }

    public static Border Pill(string text, string bgKey = "Brush.AccentSoft", string fgKey = "Brush.AccentInk")
    {
        var t = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold };
        t.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        var b = new Border { Child = t, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(Border.BackgroundProperty, bgKey);
        return b;
    }

    public static Border Badge(int count)
    {
        var t = new TextBlock { Text = count > 99 ? "99+" : count.ToString(), FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Brush.AccentText");
        var b = new Border { Child = t, CornerRadius = new CornerRadius(10), MinWidth = 20, Height = 20, Padding = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
        return b;
    }

    // ----- Times (12-hour) -----

    public static string Time(DateTime utc) => utc.ToLocalTime().ToString("h:mm tt");

    /// <summary>"2:08 PM" today, "Yesterday", "Mon" this week, else "Dec 3" / "Dec 3, 2025".</summary>
    public static string When(DateTime utc)
    {
        var t = utc.ToLocalTime();
        var today = DateTime.Today;
        if (t.Date == today) return t.ToString("h:mm tt");
        if (t.Date == today.AddDays(-1)) return "Yesterday";
        if (t.Date > today.AddDays(-7)) return t.ToString("ddd");
        return t.Year == today.Year ? t.ToString("MMM d") : t.ToString("MMM d, yyyy");
    }

    public static string DayHeading(DateTime utc)
    {
        var d = utc.ToLocalTime().Date;
        if (d == DateTime.Today) return "Today";
        if (d == DateTime.Today.AddDays(-1)) return "Yesterday";
        return d.Year == DateTime.Today.Year ? d.ToString("dddd, MMMM d") : d.ToString("dddd, MMMM d, yyyy");
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} hr {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} sec" : $"{t.Seconds} sec";

    public static string Size(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024d / 1024:0.#} MB" : bytes >= 1024 ? $"{bytes / 1024d:0} KB" : $"{bytes} bytes";

    public static string LastSeen(UserCard u) => u.Presence != Presence.Offline ? PresenceText(u.Presence)
        : u.LastSeen is DateTime s ? $"Last seen {(s.ToLocalTime().Date == DateTime.Today ? Time(s) : When(s))}" : "Offline";

    /// <summary>Asks a yes/no question in RingHawk's own dialog.</summary>
    public static bool Confirm(string title, string message, string yes = "OK", bool danger = false) =>
        Views.Dialog.Ask(title, message, yes, danger);

    public static void Error(string message) => Views.Dialog.Show("Something went wrong", message);

    /// <summary>Runs an action that talks to the server, showing its message if it fails. Returns whether it worked.</summary>
    public static async Task<bool> Try(Func<Task> action, string? doneToast = null)
    {
        try
        {
            await action();
            if (doneToast != null) Toaster.Show(doneToast);
            return true;
        }
        catch (SyncApiException e) { Toaster.Show(e.Message); return false; }
        catch (System.Security.Cryptography.CryptographicException) { Toaster.Show("That couldn't be unlocked on this device."); return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Toaster.Show(e.Message); return false; }
    }

    // ----- Page building blocks -----

    /// <summary>A page's title row: big title, a muted line under it, and buttons on the right.</summary>
    public static DockPanel PageHeader(string title, string subtitle, params UIElement[] actions)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 0, 0, 20), LastChildFill = true };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var a in actions) { if (a is FrameworkElement f) f.Margin = new Thickness(8, 0, 0, 0); right.Children.Add(a); }
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        var left = new StackPanel();
        var t = new TextBlock { Text = title };
        t.SetResourceReference(FrameworkElement.StyleProperty, "PageTitle");
        left.Children.Add(t);
        if (subtitle.Length > 0) { var m = Muted(subtitle, 13.5, wrap: true); m.Margin = new Thickness(0, 4, 0, 0); left.Children.Add(m); }
        dock.Children.Add(left);
        return dock;
    }

    /// <summary>A scrolling page body with the usual page padding.</summary>
    public static ScrollViewer Scroll(UIElement content, double padding = 0) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Padding = new Thickness(padding), Focusable = false,
    };

    /// <summary>The "nothing here yet" message: an icon, a title and a line of help.</summary>
    public static StackPanel Empty(string glyph, string title, string text, UIElement? action = null)
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 380, Margin = new Thickness(20, 50, 20, 50) };
        var circle = new Border { Width = 64, Height = 64, CornerRadius = new CornerRadius(32), HorizontalAlignment = HorizontalAlignment.Center, Child = Icon(glyph, 26, "Brush.AccentInk") };
        circle.SetResourceReference(Border.BackgroundProperty, "Brush.AccentSoft");
        sp.Children.Add(circle);
        var t = Text(title, 17, FontWeights.SemiBold);
        t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 16, 0, 6);
        sp.Children.Add(t);
        var m = Muted(text, 13, wrap: true);
        m.TextAlignment = TextAlignment.Center;
        sp.Children.Add(m);
        if (action is FrameworkElement f) { f.HorizontalAlignment = HorizontalAlignment.Center; f.Margin = new Thickness(0, 18, 0, 0); sp.Children.Add(f); }
        return sp;
    }

    public static TextBlock Section(string text)
    {
        var t = new TextBlock { Text = text.ToUpperInvariant() };
        t.SetResourceReference(FrameworkElement.StyleProperty, "SectionLabel");
        return t;
    }

    /// <summary>A pop-up menu shown under a button.</summary>
    public static ContextMenu Menu(params (string Text, Action? Click)[] items)
    {
        var menu = new ContextMenu();
        foreach (var (text, click) in items)
        {
            if (text == "-") { menu.Items.Add(new Separator()); continue; }
            var mi = new MenuItem { Header = text, IsEnabled = click != null };
            if (click != null) mi.Click += (_, _) => click();
            menu.Items.Add(mi);
        }
        return menu;
    }

    public static void ShowMenu(FrameworkElement under, ContextMenu menu)
    {
        menu.PlacementTarget = under;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>A clickable row (list item) with hover highlight.</summary>
    public static Button Row(UIElement content, Action click, bool selected = false)
    {
        var b = new Button { Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = selected ? "selected" : null };
        b.SetResourceReference(FrameworkElement.StyleProperty, "ListRow");
        b.Click += (_, _) => click();
        return b;
    }
}
