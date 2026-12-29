using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using RingHawk.Core;
using RingHawk.Models;
using RingHawk.Services;
using RingHawk.Views;

namespace RingHawk;

public partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }

    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.2) };
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private bool _idle;
    private static RingClient C => RingClient.Current;

    public MainWindow()
    {
        InitializeComponent();
        Instance = this;

        NavList.ItemsSource = ModuleCatalog.Sidebar;
        StatusText.Text = $"RingHawk {App.VersionText} · Bytehawk Studio";

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Toast.Visibility = Visibility.Collapsed;
        };

        App.ThemeChanged += OnThemeChanged;
        App.DoNotDisturbChanged += UpdateDnd;
        SourceInitialized += (_, _) => SystemTheme.ApplyTitleBar(this, App.IsDark);
        UpdateThemeButton();
        UpdateDnd();

        C.SignedInChanged += OnSignedInChanged;
        C.ConnectionChanged += _ => UpdateConnection();
        C.ProfileChanged += UpdateAccount;
        C.ConversationsChanged += UpdateBadges;
        C.ContactsChanged += UpdateBadges;
        C.VoicemailChanged += () => _ = RefreshVoicemailCountAsync();
        C.CallsChanged += () => _ = RefreshMissedCountAsync();
        C.MessageArrived += OnMessageArrived;

        // Away after 10 minutes without using the mouse or keyboard
        _idleTimer.Tick += async (_, _) =>
        {
            bool idle = IdleTime() > TimeSpan.FromMinutes(10);
            if (idle == _idle || C.Live == null) return;
            _idle = idle;
            await C.Live.SetIdleAsync(idle);
        };
        _idleTimer.Start();

        Loaded += async (_, _) =>
        {
            UpdateAccount();
            UpdateConnection();
            if (SelfTest.IsRunning)
            {
                ShowSignedOutOrPages();
                if (App.StartPage == "settings") ShowSettings(); else GoTo(App.StartPage ?? ModuleCatalog.Home.Key);
                int failed = await SelfTest.RunAsync(this);
                Application.Current.Shutdown(failed);
                return;
            }
            ConnText.Text = "Signing in…";
            bool resumed = await C.ResumeAsync();
            if (!resumed) ShowSignedOutOrPages();
            if (App.StartPage == "settings") ShowSettings(); else GoTo(App.StartPage ?? ModuleCatalog.Home.Key);
        };
        Activated += (_, _) => (PageHost.Content as ChatsView)?.MarkReadIfVisible();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The close button keeps RingHawk running in the notification area so calls and messages still come in.
        if (!App.IsQuitting && !SelfTest.IsRunning && App.Settings.CloseToTray && C.IsSignedIn)
        {
            e.Cancel = true;
            Hide();
            if (App.Settings.StartMinimizedHint)
            {
                App.Settings.StartMinimizedHint = false;
                App.Settings.Save();
                Notifier.Notify("RingHawk is still running", "You'll still get calls and messages. Right-click the RingHawk icon by the clock to quit.", sound: false, force: true);
            }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        App.ThemeChanged -= OnThemeChanged;
        base.OnClosed(e);
        if (!App.IsQuitting && !SelfTest.IsRunning) App.Quit();
    }

    // ----- Signed in / out -----

    private void OnSignedInChanged()
    {
        ShowSignedOutOrPages();
        UpdateAccount();
        UpdateConnection();
        UpdateBadges();
        if (C.IsSignedIn)
        {
            _ = RefreshVoicemailCountAsync();
            _ = RefreshMissedCountAsync();
            GoTo(ModuleCatalog.Home.Key);
        }
    }

    private void ShowSignedOutOrPages()
    {
        if (C.IsSignedIn)
        {
            SignInHost.Content = null;
            SignInHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            SignInHost.Content ??= new SignInView();
            SignInHost.Visibility = Visibility.Visible;
        }
    }

    public bool SignInVisible => SignInHost.Visibility == Visibility.Visible && SignInHost.Content is SignInView;
    public void ShowSearchForTest(string q) => SetPage(new SearchView(q));
    public void ShowSignInForTest() { SignInHost.Content = new SignInView(); SignInHost.Visibility = Visibility.Visible; }

    // ----- Navigation -----

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModuleInfo module })
            Show(module);
    }

    /// <summary>Selects a sidebar section by key ("chats", "calls", …). Unknown keys open Chats.</summary>
    public void GoTo(string key)
    {
        var module = ModuleCatalog.Find(key) ?? ModuleCatalog.Home;
        if (module.IsSelected) Show(module);
        else module.IsSelected = true; // fires Nav_Checked → Show
    }

    private void Show(ModuleInfo module) => SetPage(module.Key switch
    {
        "calls" => new CallsView(),
        "contacts" => new ContactsView(),
        "meetings" => new MeetingsView(),
        "voicemail" => new VoicemailView(),
        _ => new ChatsView(),
    });

    public object? CurrentPage => PageHost.Content;

    private void SetPage(object page) => PageHost.Content = page;

    /// <summary>Opens Chats with a conversation selected.</summary>
    public void OpenChat(string conversationId)
    {
        GoTo(ModuleCatalog.Home.Key);
        (PageHost.Content as ChatsView)?.Select(conversationId);
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => ShowSettings();

    public void ShowSettings(string? section = null)
    {
        foreach (var m in ModuleCatalog.Sidebar) m.IsSelected = false;
        SetPage(new SettingsView(section));
    }

    private void Theme_Click(object sender, RoutedEventArgs e) =>
        App.SetThemePreference(App.IsDark ? AppTheme.Light : AppTheme.Dark);

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { SearchBox.Clear(); return; }
        if (e.Key != Key.Enter) return;
        string q = SearchBox.Text.Trim();
        if (q.Length == 0 || !C.IsSignedIn) return;
        foreach (var m in ModuleCatalog.Sidebar) m.IsSelected = false;
        SetPage(new SearchView(q));
    }

    private void Dnd_Click(object sender, RoutedEventArgs e) => App.SetDoNotDisturb(!App.Settings.DoNotDisturb);

    private void UpdateDnd()
    {
        bool on = App.Settings.DoNotDisturb;
        DndGlyph.SetResourceReference(TextBlock.ForegroundProperty, on ? "Brush.Busy" : "Brush.Text");
        DndButton.ToolTip = on ? "Do Not Disturb is on (click to turn off)" : "Turn on Do Not Disturb";
    }

    private async void NewCall_Click(object sender, RoutedEventArgs e)
    {
        if (!C.IsSignedIn) return;
        var people = PeoplePicker.Pick("Start a call", "Pick one person for a call, or several for a group call.", "Next");
        if (people == null || people.Count == 0) return;
        int pick = Dialog.Choose("Video or voice?",
            people.Count == 1 ? $"How do you want to call {people[0].DisplayName}?" : $"Start a group call with {people.Count} people.",
            "Voice call", "Video call");
        if (pick < 0) return;
        bool video = pick == 1;
        await Ui.Try(async () =>
        {
            var conv = people.Count == 1 ? await C.DirectChatAsync(people[0]) : await C.GroupAsync(people, null);
            await CallManager.StartAsync(conv, video);
        });
    }

    private void Bell_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<(string, Action?)>();
        int requests = C.PendingRequests, missed = C.NewMissedCalls, vm = C.UnheardVoicemail, unread = C.UnreadMessages;
        if (unread > 0) items.Add(($"{unread} unread message{(unread == 1 ? "" : "s")}", () => GoTo("chats")));
        if (requests > 0) items.Add(($"{requests} contact request{(requests == 1 ? "" : "s")}", () => GoTo("contacts")));
        if (missed > 0) items.Add(($"{missed} missed call{(missed == 1 ? "" : "s")}", () => GoTo("calls")));
        if (vm > 0) items.Add(($"{vm} new voicemail{(vm == 1 ? "" : "s")}", () => GoTo("voicemail")));
        if (items.Count == 0) items.Add(("You're all caught up", null));
        items.Add(("-", null));
        items.Add(("Notification settings", () => ShowSettings("notifications")));
        Ui.ShowMenu(BellButton, Ui.Menu([.. items]));
    }

    // ----- Account card and status -----

    private void AccountCard_Click(object sender, RoutedEventArgs e)
    {
        if (!C.IsSignedIn) { ShowSignedOutOrPages(); return; }
        string current = C.Profile?.Status ?? Presence.Available;
        var menu = new ContextMenu();
        foreach (var (status, label) in new[] { (Presence.Available, "Available"), (Presence.Away, "Away"), (Presence.Busy, "Busy (no ringing sounds)"), (Presence.Invisible, "Invisible (appear offline)") })
        {
            var mi = new MenuItem { Header = label, IsChecked = current == status };
            mi.Click += async (_, _) => await Ui.Try(async () => await SetStatusAsync(status, C.Profile?.StatusMessage));
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var msg = new MenuItem { Header = string.IsNullOrEmpty(C.Profile?.StatusMessage) ? "Set a status message…" : "Change status message…" };
        msg.Click += async (_, _) =>
        {
            var text = Dialog.Prompt("Status message", "Let people know what you're up to. Leave it empty to clear it.", C.Profile?.StatusMessage ?? "", "Save", 140);
            if (text != null) await Ui.Try(async () => await SetStatusAsync(C.Profile?.Status ?? Presence.Available, text.Length == 0 ? null : text));
        };
        menu.Items.Add(msg);
        var profile = new MenuItem { Header = "Profile and account" };
        profile.Click += (_, _) => ShowSettings("account");
        menu.Items.Add(profile);
        menu.Items.Add(new Separator());
        var signOut = new MenuItem { Header = "Sign out" };
        signOut.Click += async (_, _) =>
        {
            if (!Dialog.Ask("Sign out?", "You won't get calls or messages on this PC until you sign in again.", "Sign out", danger: true)) return;
            CallManager.HangUpAll();
            await C.SignOutAsync();
        };
        menu.Items.Add(signOut);
        Ui.ShowMenu((FrameworkElement)sender, menu);
    }

    private static async Task SetStatusAsync(string status, string? message)
    {
        await C.Api!.SetStatusAsync(new StatusRequest(status, message));
        await C.RefreshProfileAsync();
    }

    private void UpdateAccount()
    {
        if (C.IsSignedIn)
        {
            string name = C.DisplayName(C.Username);
            string status = C.Profile?.Status ?? Presence.Available;
            AccountName.Text = name;
            AccountStatus.Text = string.IsNullOrEmpty(C.Profile?.StatusMessage) ? Ui.PresenceText(status) : C.Profile!.StatusMessage;
            AccountAvatar.Content = Ui.Avatar(C.Username, name, 36, status == Presence.Invisible ? Presence.Offline : status, "Brush.SidebarCard");
            TopAvatar.Content = Ui.Avatar(C.Username, name, 34);
            TopAvatar.Visibility = Visibility.Visible;
        }
        else
        {
            AccountName.Text = "Not signed in";
            AccountStatus.Text = "Click to sign in";
            var g = new Grid();
            var circle = new Ellipse();
            circle.SetResourceReference(Shape.FillProperty, "Brush.SidebarSelected");
            g.Children.Add(circle);
            g.Children.Add(Ui.Icon("\uE77B", 15, "Brush.SidebarMuted"));
            AccountAvatar.Content = g;
            TopAvatar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateConnection()
    {
        string dot, text;
        if (!C.IsSignedIn) { dot = "Brush.Offline"; text = "Not signed in"; }
        else if (!C.IsConnected) { dot = "Brush.Away"; text = "Connecting…"; }
        else
        {
            string s = C.Profile?.Status ?? Presence.Available;
            dot = Ui.PresenceBrushKey(s == Presence.Invisible ? Presence.Offline : s);
            text = App.Settings.DoNotDisturb ? "Do Not Disturb" : Ui.PresenceText(s);
        }
        ConnDot.SetResourceReference(Shape.FillProperty, dot);
        ConnText.Text = text;
        ConnPill.ToolTip = C.IsSignedIn ? $"Signed in as {C.Username} on {C.ServerAddress}" : null;
        ServerText.Text = C.IsSignedIn ? $"{(C.IsConnected ? "Connected to" : "Reconnecting to")} {C.Server?.Name ?? C.ServerAddress}" : "";
    }

    // ----- Badges -----

    public void UpdateBadges()
    {
        ModuleCatalog.Find("chats")!.Badge = C.UnreadMessages;
        ModuleCatalog.Find("contacts")!.Badge = C.PendingRequests;
        ModuleCatalog.Find("calls")!.Badge = C.NewMissedCalls;
        ModuleCatalog.Find("voicemail")!.Badge = C.UnheardVoicemail;
        BellDot.Visibility = C.PendingRequests + C.NewMissedCalls + C.UnheardVoicemail > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateConnection();
        UpdateAccount();
        int unread = C.UnreadMessages;
        Title = unread > 0 ? $"({unread}) RingHawk" : "RingHawk";
    }

    public async Task RefreshVoicemailCountAsync()
    {
        if (C.Api == null) return;
        try { C.UnheardVoicemail = (await C.Api.VoicemailAsync()).Voicemail.Count(v => !v.Heard); } catch (SyncApiException) { return; }
        UpdateBadges();
    }

    public async Task RefreshMissedCountAsync()
    {
        if (C.Api == null) return;
        try
        {
            var log = await C.Api.CallLogAsync(limit: 50);
            var seen = App.Settings.MissedCallsSeen;
            C.NewMissedCalls = log.Calls.Count(c => c.Status == CallStatus.Missed && c.StartedBy != C.Username && c.StartedAt > seen);
        }
        catch (SyncApiException) { return; }
        UpdateBadges();
    }

    private async void OnMessageArrived(MessageEnvelope m)
    {
        if (m.Sender == C.Username || !C.Conversations.TryGetValue(m.ConversationId, out var conv)) return;
        // Chats shows and marks it read itself when it's on screen
        if (PageHost.Content is ChatsView chats && chats.IsShowing(m.ConversationId) && Notifier.AppInFront) return;
        if (conv.Muted || CallManager.IsInCall(m.ConversationId)) return;
        string who = C.DisplayName(m.Sender);
        string text = "New message";
        try
        {
            var body = await C.Keys!.OpenAsync(conv, m);
            text = Describe(body, m.Kind);
        }
        catch (Exception e) when (e is SyncApiException or System.Security.Cryptography.CryptographicException) { /* keep "New message" */ }
        if (text.Length == 0) return; // reactions don't notify
        string title = conv.Kind == ConversationKind.Direct ? who : $"{who} in {C.TitleOf(conv)}";
        Notifier.Notify(title, text, () => OpenChat(conv.Id));
    }

    /// <summary>A one-line description of a message for notifications and the chat list.</summary>
    public static string Describe(MessageBody? body, string kind = MessageKind.Message)
    {
        if (body == null) return "Message";
        if (kind == MessageKind.Voicemail || body.Type == BodyType.Voicemail) return body.File?.Video == true ? "Left a video message" : "Left a voice message";
        return body.Type switch
        {
            BodyType.Text => body.Text ?? "",
            BodyType.Image => "Sent a photo" + (string.IsNullOrEmpty(body.Text) ? "" : ": " + body.Text),
            BodyType.File => "Sent a file: " + (body.File?.Name ?? "file"),
            BodyType.Reaction => "",
            _ => "Message",
        };
    }

    // ----- Theme -----

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        UpdateThemeButton();
        SystemTheme.ApplyTitleBar(this, App.IsDark);
    }

    private void UpdateThemeButton()
    {
        // Sun when dark (click for light), moon when light (click for dark).
        ThemeGlyph.Text = App.IsDark ? "\uE706" : "\uE708";
        ThemeLabel.Text = App.IsDark ? "Light mode" : "Dark mode";
        ThemeButton.ToolTip = App.IsDark ? "Switch to light mode" : "Switch to dark mode";
    }

    // ----- Toast -----

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ----- Idle time (for automatic Away) -----

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    private static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }
}
