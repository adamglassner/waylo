using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Settings: your profile and account, privacy and blocked people, notifications and sounds, calls, appearance.</summary>
public sealed class SettingsView : RingPage
{
    private static RingClient C => RingClient.Current;
    private readonly string? _section;
    private readonly StackPanel _page = new() { Margin = new Thickness(32, 26, 32, 40), MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ScrollViewer _scroll;
    private readonly Dictionary<string, FrameworkElement> _anchors = [];
    private bool _ready;

    public SettingsView(string? section = null)
    {
        _section = section;
        _scroll = Ui.Scroll(_page);
        Content = _scroll;
    }

    protected override void Attach()
    {
        Listen(() => C.ProfileChanged += Build, () => C.ProfileChanged -= Build);
        Listen(() => C.ContactsChanged += Build, () => C.ContactsChanged -= Build);
        Build();
        if (_section != null && _anchors.TryGetValue(_section, out var a))
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => a.BringIntoView(new Rect(0, 0, 1, 600)));
    }

    private void Build()
    {
        double offset = _scroll.VerticalOffset;
        _ready = false;
        _page.Children.Clear();
        _anchors.Clear();
        _page.Children.Add(Ui.PageHeader("Settings", "Your profile, privacy, notifications and how RingHawk looks."));
        if (C.IsSignedIn)
        {
            Account();
            Privacy();
        }
        Notifications();
        Calls();
        Appearance();
        About();
        _ready = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => _scroll.ScrollToVerticalOffset(offset));
    }

    private StackPanel Card(string key, string title, string? help = null)
    {
        var sp = new StackPanel();
        sp.Children.Add(Ui.Section(title));
        if (help != null) { var h = Ui.Muted(help, 12.5, wrap: true); h.Margin = new Thickness(0, -4, 0, 12); sp.Children.Add(h); }
        var card = Ui.Card(sp);
        card.Margin = new Thickness(0, 0, 0, 14);
        _page.Children.Add(card);
        _anchors[key] = card;
        return sp;
    }

    private CheckBox Switch(string text, bool value, Action<bool> changed, string? help = null)
    {
        object content = text;
        if (help != null)
        {
            var sp = new StackPanel();
            sp.Children.Add(Ui.Text(text, 13.5));
            sp.Children.Add(Ui.Muted(help, 12, wrap: true));
            content = sp;
        }
        var cb = new CheckBox { Content = content, IsChecked = value };
        cb.SetResourceReference(StyleProperty, "Switch");
        cb.Checked += (_, _) => { if (_ready) changed(true); };
        cb.Unchecked += (_, _) => { if (_ready) changed(false); };
        return cb;
    }

    private static WrapPanel Buttons(params Button[] buttons)
    {
        var w = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var b in buttons) { b.Margin = new Thickness(0, 0, 8, 8); w.Children.Add(b); }
        return w;
    }

    // ----- Account -----

    private void Account()
    {
        var p = C.Profile;
        var sp = Card("account", "Profile and account");
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var av = Ui.Avatar(C.Username, C.DisplayName(C.Username), 72);
        av.Margin = new Thickness(0, 0, 18, 0);
        DockPanel.SetDock(av, Dock.Left);
        row.Children.Add(av);
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(Ui.Text(C.DisplayName(C.Username), 18, FontWeights.SemiBold));
        info.Children.Add(Ui.Muted($"Username {C.Username} · {C.ServerAddress}", 12.5));
        if (!string.IsNullOrEmpty(p?.StatusMessage)) info.Children.Add(Ui.Muted($"Status: {p.StatusMessage}", 12.5));
        row.Children.Add(info);
        sp.Children.Add(row);
        sp.Children.Add(Buttons(
            Ui.Button("Change name", (_, _) => _ = ChangeNameAsync()),
            Ui.Button("Change picture", (_, _) => _ = ChangePictureAsync()),
            Ui.Button("Remove picture", (_, _) => _ = Ui.Try(async () => { await C.Api!.SetAvatarAsync(null); C.ForgetAvatar(C.Username); await C.RefreshProfileAsync(); }, "Picture removed.")),
            Ui.Button("Change password", (_, _) => _ = ChangePasswordAsync()),
            Ui.Button("Your devices", (_, _) => _ = DevicesAsync())));
        var note = Ui.Muted("Your password also locks your messages. If you forget it, the recovery key you saved when you made your account gets you back in.", 12, wrap: true);
        note.Margin = new Thickness(0, 4, 0, 10);
        sp.Children.Add(note);
        var signOut = Ui.Button("Sign out", async (_, _) =>
        {
            if (!Dialog.Ask("Sign out?", "You won't get calls or messages on this PC until you sign in again.", "Sign out", danger: true)) return;
            CallManager.HangUpAll();
            await C.SignOutAsync();
        }, "GhostButton");
        signOut.HorizontalAlignment = HorizontalAlignment.Left;
        sp.Children.Add(signOut);
    }

    private static async Task ChangeNameAsync()
    {
        var name = Dialog.Prompt("Your name", "What people see in chats and calls.", C.DisplayName(C.Username), "Save", Protocol.MaxDisplayName);
        if (string.IsNullOrWhiteSpace(name)) return;
        await Ui.Try(async () => { await C.Api!.UpdateProfileAsync(new ProfileRequest(name, null)); await C.RefreshProfileAsync(); }, "Name changed.");
    }

    private static async Task ChangePictureAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose a profile picture", Filter = "Pictures|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp" };
        if (dlg.ShowDialog() != true) return;
        byte[] png;
        try { png = SquarePng(await File.ReadAllBytesAsync(dlg.FileName), 256); }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            Toaster.Show("That picture couldn't be opened. Try a JPG or PNG.");
            return;
        }
        await Ui.Try(async () => { await C.Api!.SetAvatarAsync(png); C.ForgetAvatar(C.Username); await C.RefreshProfileAsync(); }, "Picture changed.");
    }

    /// <summary>Crops the middle square of a picture and scales it to size × size, as PNG.</summary>
    public static byte[] SquarePng(byte[] image, int size)
    {
        var src = new BitmapImage();
        src.BeginInit();
        src.CacheOption = BitmapCacheOption.OnLoad;
        src.StreamSource = new MemoryStream(image);
        src.EndInit();
        int side = Math.Min(src.PixelWidth, src.PixelHeight);
        var crop = new CroppedBitmap(src, new Int32Rect((src.PixelWidth - side) / 2, (src.PixelHeight - side) / 2, side, side));
        var scaled = new TransformedBitmap(crop, new ScaleTransform((double)size / side, (double)size / side));
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(scaled));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static async Task ChangePasswordAsync()
    {
        var current = Dialog.Password();
        var next = Dialog.Password();
        var confirm = Dialog.Password();
        var form = new StackPanel();
        form.Children.Add(Dialog.Field("Current password", current));
        form.Children.Add(Dialog.Field("New password", next, "At least 8 characters."));
        form.Children.Add(Dialog.Field("Confirm new password", confirm));
        var d = new Dialog("Change password", 440) { Body = form };
        d.Validate = () =>
        {
            if (next.Password != confirm.Password) { Toaster.Show("The new passwords don't match."); return false; }
            if (next.Password.Length < 8) { Toaster.Show("Use at least 8 characters."); return false; }
            return true;
        };
        d.AddButton("Cancel", result: false);
        d.AddButton("Change password", isDefault: true, result: true);
        d.Loaded += (_, _) => current.Focus();
        if (d.ShowDialog() != true) return;
        await Ui.Try(async () =>
        {
            await SyncAccount.ChangePasswordAsync(C.Api!, C.Username, current.Password, next.Password, C.Me!.DataKey);
            Toaster.Show("Password changed. Your other devices need to sign in again.");
        });
    }

    private static async Task DevicesAsync()
    {
        AccountResponse acct;
        try { acct = await C.Api!.AccountAsync(); }
        catch (SyncApiException e) { Toaster.Show(e.Message); return; }
        var sp = new StackPanel();
        Dialog? d = null;
        foreach (var dev in acct.Devices.OrderByDescending(x => x.IsThisDevice).ThenByDescending(x => x.LastSeen))
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            var icon = Ui.Icon(dev.Platform.Contains("Android", StringComparison.OrdinalIgnoreCase) || dev.Platform.Contains("iOS", StringComparison.OrdinalIgnoreCase) ? "\uE8EA" : "\uE7F8", 20, "Brush.TextMuted");
            icon.Margin = new Thickness(0, 0, 12, 0);
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            if (!dev.IsThisDevice)
            {
                var b = Ui.Button("Sign out", async (_, _) =>
                {
                    if (!Dialog.Ask("Sign out that device?", $"{dev.Name} will need your password to sign in again.", "Sign out", danger: true)) return;
                    if (await Ui.Try(() => C.Api!.SignOutDeviceAsync(dev.Id), $"Signed out {dev.Name}.")) d?.Close();
                }, "LinkButton");
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }
            var names = new StackPanel();
            names.Children.Add(Ui.Text(dev.Name + (dev.IsThisDevice ? " (this PC)" : ""), 13.5, FontWeights.SemiBold));
            names.Children.Add(Ui.Muted($"{dev.Platform} · RingHawk {dev.AppVersion} · Last used {Ui.When(dev.LastSeen)}", 12));
            row.Children.Add(names);
            sp.Children.Add(row);
        }
        d = new Dialog("Your devices", 500) { Body = new ScrollViewer { Content = sp, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        d.AddButton("Close", isDefault: true, result: true);
        d.ShowDialog();
    }

    // ----- Privacy -----

    private void Privacy()
    {
        var p = C.Profile?.Privacy ?? new PrivacySettings(PrivacySettings.ContactsOnly, true, true);
        var sp = Card("privacy", "Privacy");
        async Task Save(PrivacySettings s) { await Ui.Try(async () => { await C.Api!.SetPrivacyAsync(s); await C.RefreshProfileAsync(); }); }
        sp.Children.Add(Switch("Only my contacts can call me", p.WhoCanCall == PrivacySettings.ContactsOnly,
            on => _ = Save(p with { WhoCanCall = on ? PrivacySettings.ContactsOnly : PrivacySettings.Everyone }),
            "When this is off, anyone on your server can ring you."));
        sp.Children.Add(Switch("Read receipts", p.ReadReceipts, on => _ = Save(p with { ReadReceipts = on }),
            "Let people see when you've read their messages. If you turn this off, you won't see theirs either."));
        sp.Children.Add(Switch("Let people find me in search", p.Discoverable, on => _ = Save(p with { Discoverable = on }),
            "When this is off, people need your exact username to add you."));

        var blocked = C.Contacts.Where(c => c.State == ContactState.Blocked).ToList();
        var label = Ui.Text("Blocked people", 13.5, FontWeights.SemiBold);
        label.Margin = new Thickness(0, 14, 0, 6);
        sp.Children.Add(label);
        if (blocked.Count == 0) sp.Children.Add(Ui.Muted("You haven't blocked anyone.", 12.5));
        foreach (var b in blocked)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var av = Ui.Avatar(b.User.Username, b.User.DisplayName, 32);
            av.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(av, Dock.Left);
            row.Children.Add(av);
            var un = Ui.Button("Unblock", async (_, _) => await Ui.Try(async () => { await C.Api!.UnblockAsync(b.User.Username); await C.RefreshContactsAsync(); }, $"Unblocked {b.User.DisplayName}."), "LinkButton");
            DockPanel.SetDock(un, Dock.Right);
            row.Children.Add(un);
            var t = Ui.Text($"{b.User.DisplayName} ({b.User.Username})", 13.5);
            t.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(t);
            sp.Children.Add(row);
        }
    }

    // ----- Notifications -----

    private void Notifications()
    {
        var s = App.Settings;
        var sp = Card("notifications", "Notifications and sounds");
        sp.Children.Add(Switch("Do Not Disturb", s.DoNotDisturb, on => App.SetDoNotDisturb(on),
            "No sounds or pop-ups. Calls don't ring; callers can leave voicemail."));
        sp.Children.Add(Switch("Pop-up notifications", s.DesktopNotifications, on => { s.DesktopNotifications = on; s.Save(); },
            "Show a Windows notification for new messages and calls while RingHawk isn't in front."));
        sp.Children.Add(Switch("Message sound", s.MessageSounds, on => { s.MessageSounds = on; s.Save(); }));
        sp.Children.Add(Switch("Ringtone and call sounds", s.CallSounds, on => { s.CallSounds = on; s.Save(); }));
        sp.Children.Add(Switch("Keep running when I close the window", s.CloseToTray, on => { s.CloseToTray = on; s.Save(); },
            "RingHawk stays by the clock so calls and messages still come in. Right-click its icon to quit."));
        sp.Children.Add(Buttons(
            Ui.Button("Play ringtone", (_, _) => { Sounds.Play(Sounds.Ringtone); StopLater(Sounds.Ringtone, 6); }, "GhostButton", "\uE768"),
            Ui.Button("Play outgoing call", (_, _) => { Sounds.Play(Sounds.Outgoing); StopLater(Sounds.Outgoing, 6); }, "GhostButton", "\uE768"),
            Ui.Button("Play message sound", (_, _) => Sounds.Play(Sounds.Message), "GhostButton", "\uE768"),
            Ui.Button("Play end call", (_, _) => Sounds.Play(Sounds.EndCall), "GhostButton", "\uE768")));
    }

    private static void StopLater(string sound, int seconds)
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        t.Tick += (_, _) => { t.Stop(); Sounds.Stop(sound); };
        t.Start();
    }

    // ----- Calls -----

    private void Calls()
    {
        var s = App.Settings;
        var sp = Card("calls", "Calls, camera and microphone",
            "Calls go straight between devices when they can, encrypted end to end. Your camera and microphone are only on during a call.");
        sp.Children.Add(Switch("Join calls with my microphone muted", s.StartMuted, on => { s.StartMuted = on; s.Save(); }));
        sp.Children.Add(Switch("Join video calls with my camera off", s.StartCameraOff, on => { s.StartCameraOff = on; s.Save(); }));
        sp.Children.Add(Switch("Reduce background noise", s.NoiseSuppression, on => { s.NoiseSuppression = on; s.Save(); }));
        sp.Children.Add(Buttons(Ui.Button("Test camera, microphone and speakers", (_, _) => OpenDeviceTest(), "PrimaryButton", "\uE714")));
        var chosen = Ui.Muted(s.Camera == null && s.Microphone == null ? "Using Windows' default camera and microphone." : "Using the camera and microphone you picked in the test.", 12);
        sp.Children.Add(chosen);
    }

    /// <summary>Opens the camera and microphone test (the call page in its devices mode). Choices are saved for calls.</summary>
    public static void OpenDeviceTest()
    {
        var w = new CallWindow("Test camera and microphone", 780, 600);
        w.PageMessage += (type, msg) =>
        {
            if (type == "ready")
                w.Post(new JsonObject
                {
                    ["type"] = "init", ["mode"] = "devices", ["title"] = "Test camera and microphone",
                    ["me"] = new JsonObject { ["sessionId"] = "", ["username"] = C.Username, ["displayName"] = C.IsSignedIn ? C.DisplayName(C.Username) : "You" },
                    ["prefs"] = new JsonObject
                    {
                        ["camera"] = App.Settings.Camera, ["mic"] = App.Settings.Microphone, ["speaker"] = App.Settings.Speaker,
                        ["noiseSuppression"] = App.Settings.NoiseSuppression,
                    },
                });
            else if (type == "device-choice")
            {
                App.Settings.Camera = msg["camera"]?.GetValue<string>();
                App.Settings.Microphone = msg["mic"]?.GetValue<string>();
                App.Settings.Speaker = msg["speaker"]?.GetValue<string>();
                if (msg["noiseSuppression"] is JsonValue ns && ns.TryGetValue(out bool b)) App.Settings.NoiseSuppression = b;
                App.Settings.Save();
            }
            else if (type == "hangup") w.Close();
        };
        w.Show();
    }

    // ----- Appearance -----

    private void Appearance()
    {
        var sp = Card("appearance", "Appearance");
        foreach (var (mode, label) in new[] { (AppTheme.System, "Match Windows (light or dark)"), (AppTheme.Light, "Light"), (AppTheme.Dark, "Dark") })
        {
            var rb = new RadioButton { Content = label, GroupName = "Theme", IsChecked = App.Settings.Theme == mode, Margin = new Thickness(0, 4, 0, 4) };
            rb.Checked += (_, _) => { if (_ready) App.SetThemePreference(mode); };
            sp.Children.Add(rb);
        }
    }

    // ----- About -----

    private void About()
    {
        var sp = Card("about", "About RingHawk");
        sp.Children.Add(Ui.Text($"RingHawk {App.VersionText}", 14, FontWeights.SemiBold));
        sp.Children.Add(Ui.Muted("Video calls, voice calls and chat with your family and friends. By Bytehawk Studio.", 12.5, wrap: true));
        if (C.Server is { } srv)
            sp.Children.Add(Ui.Muted($"Server: {srv.Name} (RingHawk Server {srv.Version}) at {C.ServerAddress}", 12.5, wrap: true));
        var enc = Ui.Muted("Messages, photos, files, voicemail and group names are end-to-end encrypted with keys only your devices have. Calls use WebRTC encryption (DTLS-SRTP) and go directly between devices when possible.", 12, wrap: true);
        enc.Margin = new Thickness(0, 8, 0, 0);
        sp.Children.Add(enc);
    }
}
