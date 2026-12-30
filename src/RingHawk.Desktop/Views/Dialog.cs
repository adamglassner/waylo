using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>RingHawk's own dialog: a rounded card over the app, following the theme. Questions, prompts and small forms.</summary>
public sealed class Dialog : Window
{
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
    private readonly ContentControl _body = new() { Focusable = false };
    public Button? OkButton { get; private set; }
    /// <summary>Checked when OK is pressed; return false to keep the dialog open (after showing why).</summary>
    public Func<bool>? Validate { get; set; }

    public Dialog(string title, double width = 460)
    {
        Owner = Application.Current?.MainWindow is { IsVisible: true } w && w != this ? w : null;
        WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = Owner == null;
        SizeToContent = SizeToContent.Height;
        Width = width + 40;
        Title = title;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        SetResourceReference(ForegroundProperty, "Brush.Text");

        var titleText = new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        titleText.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        var stack = new StackPanel();
        stack.Children.Add(titleText);
        stack.Children.Add(_body);
        stack.Children.Add(_buttons);
        var card = new Border
        {
            Child = stack, CornerRadius = new CornerRadius(14), Padding = new Thickness(26, 22, 26, 22), Margin = new Thickness(20), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 4, Opacity = 0.35 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is Border or StackPanel or TextBlock) try { DragMove(); } catch { } };
        Content = card;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; } };
    }

    public object? Body { get => _body.Content; set => _body.Content = value; }

    public Button AddButton(string text, bool isDefault = false, bool danger = false, bool? result = null, Action? onClick = null)
    {
        var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0), MinWidth = 90, IsDefault = isDefault, IsCancel = result == false };
        b.SetResourceReference(StyleProperty, isDefault ? "PrimaryButton" : "GhostButton");
        if (danger) b.SetResourceReference(BackgroundProperty, "Brush.Danger");
        b.Click += (_, _) =>
        {
            onClick?.Invoke();
            if (result == true && Validate != null && !Validate()) return;
            if (result != null) DialogResult = result;
        };
        _buttons.Children.Add(b);
        if (isDefault) OkButton = b;
        return b;
    }

    /// <summary>A short message with an OK button.</summary>
    public static void Show(string title, string message)
    {
        var d = new Dialog(title) { Body = Message(message) };
        d.AddButton("OK", isDefault: true, result: true);
        d.ShowDialog();
    }

    /// <summary>A question: true when they chose <paramref name="yes"/>.</summary>
    public static bool Ask(string title, string message, string yes = "OK", bool danger = false)
    {
        var d = new Dialog(title) { Body = Message(message) };
        d.AddButton("Cancel", result: false);
        d.AddButton(yes, isDefault: true, danger: danger, result: true);
        return d.ShowDialog() == true;
    }

    /// <summary>Several choices; returns the index of the one picked (the last is the default), or -1 when canceled.</summary>
    public static int Choose(string title, string message, params string[] options)
    {
        var d = new Dialog(title) { Body = Message(message) };
        int picked = -1;
        d.AddButton("Cancel", result: false);
        for (int i = 0; i < options.Length; i++)
        {
            int n = i;
            d.AddButton(options[i], isDefault: i == options.Length - 1, result: true, onClick: () => picked = n);
        }
        return d.ShowDialog() == true ? picked : -1;
    }

    /// <summary>Asks for one line of text. Null when canceled.</summary>
    public static string? Prompt(string title, string message, string initial = "", string ok = "OK", int maxLength = 200)
    {
        var box = Input(initial, maxLength);
        var sp = new StackPanel();
        if (message.Length > 0) { var m = Message(message); m.Margin = new Thickness(0, 0, 0, 10); sp.Children.Add(m); }
        sp.Children.Add(box);
        var d = new Dialog(title) { Body = sp };
        d.AddButton("Cancel", result: false);
        d.AddButton(ok, isDefault: true, result: true);
        d.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return d.ShowDialog() == true ? box.Text.Trim() : null;
    }

    public static TextBlock Message(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
        return t;
    }

    public static TextBox Input(string text = "", int maxLength = 200, string? placeholder = null)
    {
        var box = new TextBox { Text = text, MaxLength = maxLength };
        box.SetResourceReference(StyleProperty, "Input");
        if (placeholder != null) Placeholder.Set(box, placeholder);
        return box;
    }

    public static PasswordBox Password()
    {
        var box = new PasswordBox();
        box.SetResourceReference(StyleProperty, "PasswordInput");
        return box;
    }

    public static StackPanel Field(string label, UIElement input, string? hint = null)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        var l = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, FontSize = 13, Margin = new Thickness(0, 0, 0, 6) };
        sp.Children.Add(l);
        sp.Children.Add(input);
        if (hint != null) { var h = Ui.Muted(hint, 12, wrap: true); h.Margin = new Thickness(0, 5, 0, 0); sp.Children.Add(h); }
        return sp;
    }
}

/// <summary>Gray hint text inside an empty TextBox.</summary>
public static class Placeholder
{
    public static void Set(TextBox box, string text)
    {
        box.Tag = text;
        box.SetResourceReference(Control.StyleProperty, "Input");
    }
}
