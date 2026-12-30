using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace RingHawk.Services;

/// <summary>
/// Tells you about things that happen while RingHawk isn't in front: a notification-area icon with Windows
/// notifications, the message sound, and a flashing taskbar button. Do Not Disturb silences all of it
/// (calls still go to the call history and voicemail).
/// </summary>
public static class Notifier
{
    private static Forms.NotifyIcon? _icon;
    private static Action? _onClick;

    public static bool DoNotDisturb => App.Settings.DoNotDisturb;

    public static void Start()
    {
        if (_icon != null || SelfTest.IsRunning) return;
        try
        {
            using var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/ringhawk.ico"))?.Stream;
            _icon = new Forms.NotifyIcon
            {
                Icon = s != null ? new System.Drawing.Icon(s) : System.Drawing.SystemIcons.Application,
                Text = "RingHawk",
                Visible = true,
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Open RingHawk", null, (_, _) => Show());
            menu.Items.Add("Do Not Disturb", null, (_, _) => App.SetDoNotDisturb(!App.Settings.DoNotDisturb));
            menu.Items.Add("-");
            menu.Items.Add("Quit RingHawk", null, (_, _) => App.Quit());
            menu.Opening += (_, _) => ((Forms.ToolStripMenuItem)menu.Items[1]).Checked = App.Settings.DoNotDisturb;
            _icon.ContextMenuStrip = menu;
            _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Show(); };
            _icon.BalloonTipClicked += (_, _) => { var a = _onClick; _onClick = null; Show(); a?.Invoke(); };
        }
        catch { _icon = null; }
    }

    public static void Stop()
    {
        if (_icon == null) return;
        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
    }

    public static void Show()
    {
        var w = MainWindow.Instance;
        if (w == null) return;
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    /// <summary>The main window is in front and active.</summary>
    public static bool AppInFront => MainWindow.Instance is { IsActive: true, IsVisible: true, WindowState: not WindowState.Minimized };

    /// <summary>A Windows notification (if RingHawk isn't in front) with an optional action when it's clicked.</summary>
    public static void Notify(string title, string text, Action? onClick = null, bool sound = true, bool force = false)
    {
        if (SelfTest.IsRunning || (DoNotDisturb && !force)) return;
        if (sound && App.Settings.MessageSounds && RingClient.Current.Profile?.Status != Core.Presence.Busy) Sounds.Play(Sounds.Message, volume: 0.6);
        if (AppInFront && !force) return;
        Flash();
        if (_icon == null || !App.Settings.DesktopNotifications) return;
        _onClick = onClick;
        try { _icon.ShowBalloonTip(5000, title, text.Length > 200 ? text[..200] + "…" : text, Forms.ToolTipIcon.None); } catch { /* ignore */ }
    }

    public static void ContactRequest(string name) =>
        Notify("Contact request", $"{name} wants to add you on RingHawk.", () => MainWindow.Instance?.GoTo("contacts"));

    // ----- Taskbar flash -----

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO info);

    public static void Flash(Window? window = null)
    {
        window ??= MainWindow.Instance;
        if (window == null) return;
        try
        {
            var info = new FLASHWINFO { hwnd = new WindowInteropHelper(window).Handle, dwFlags = 2 | 12, uCount = 3, dwTimeout = 0 }; // tray button until focused
            info.cbSize = (uint)Marshal.SizeOf(info);
            FlashWindowEx(ref info);
        }
        catch { /* ignore */ }
    }
}
