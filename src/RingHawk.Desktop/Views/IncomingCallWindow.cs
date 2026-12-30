using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>The pop-up in the corner when someone calls: who it is, and Decline / Voice / Video. Plays the ringtone.</summary>
public sealed class IncomingCallWindow : Window
{
    public event Action<bool>? Answer;
    public event Action? Decline;

    public IncomingCallWindow(ConversationSummary conv, CallInfo call, bool silent)
    {
        var c = RingClient.Current;
        string caller = c.DisplayName(call.StartedBy);
        Title = $"{caller} is calling";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = true;
        ShowActivated = true;
        FontFamily = new FontFamily("Segoe UI");
        try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/ringhawk.ico")); } catch { /* ignore */ }

        var sp = new StackPanel();
        var av = Ui.Avatar(call.StartedBy, caller, 76);
        av.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(av);
        var name = Ui.Text(caller, 19, FontWeights.Bold, "Brush.Text");
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.Margin = new Thickness(0, 14, 0, 2);
        sp.Children.Add(name);
        string what = call.Video ? "Incoming video call" : "Incoming voice call";
        if (conv.Kind != ConversationKind.Direct) what += $" · {c.TitleOf(conv)}";
        var sub = Ui.Muted(what, 13);
        sub.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(sub);

        var buttons = new UniformGrid3();
        buttons.Add(RoundButton("\uE778", "Decline", "Brush.Busy", () => Decline?.Invoke()));
        buttons.Add(RoundButton("\uE717", "Voice", "Brush.LiveDot", () => Answer?.Invoke(false)));
        if (call.Video) buttons.Add(RoundButton("\uE714", "Video", "Brush.LiveDot", () => Answer?.Invoke(true)));
        buttons.Panel.Margin = new Thickness(0, 22, 0, 0);
        sp.Children.Add(buttons.Panel);

        var card = new Border
        {
            Child = sp, CornerRadius = new CornerRadius(16), Padding = new Thickness(24, 26, 24, 22), Margin = new Thickness(16), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 4, Opacity = 0.4 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        card.MouseLeftButtonDown += (_, e) => { try { DragMove(); } catch { /* ignore */ } };
        Content = card;

        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 8;
            Top = area.Bottom - ActualHeight - 8;
            if (!silent) Sounds.Play(Sounds.Ringtone, loop: true, volume: 0.8);
        };
        Closed += (_, _) => Sounds.Stop(Sounds.Ringtone);
        KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Decline?.Invoke(); };
    }

    private static FrameworkElement RoundButton(string glyph, string label, string colorKey, Action click)
    {
        var b = new Button { Width = 56, Height = 56, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = label };
        System.Windows.Automation.AutomationProperties.SetName(b, label);
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(28));
        bd.SetResourceReference(Border.BackgroundProperty, colorKey);
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        t.VisualTree = bd;
        b.Template = t;
        var icon = Ui.Icon(glyph, 22);
        icon.Foreground = Brushes.White;
        b.Content = icon;
        b.Click += (_, _) => click();
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        sp.Children.Add(b);
        var l = Ui.Muted(label, 12);
        l.HorizontalAlignment = HorizontalAlignment.Center;
        l.Margin = new Thickness(0, 6, 0, 0);
        sp.Children.Add(l);
        return sp;
    }

    /// <summary>Spreads buttons evenly across the width.</summary>
    private sealed class UniformGrid3
    {
        public readonly System.Windows.Controls.Primitives.UniformGrid Panel = new() { Rows = 1 };
        public void Add(UIElement e) => Panel.Children.Add(e);
    }
}
