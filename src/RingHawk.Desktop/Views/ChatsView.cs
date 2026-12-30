using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Chats: your conversations on the left, the open one on the right with its messages and the message box.</summary>
public sealed class ChatsView : RingPage
{
    private static RingClient C => RingClient.Current;
    /// <summary>The chat that was open last time, so going back to Chats opens it again.</summary>
    private static string? _lastOpen;

    private readonly StackPanel _list = new();
    private readonly TextBox _filter = Dialog.Input("", 60, "Search chats");
    private readonly ContentControl _pane = new() { Focusable = false };
    private ConversationPane? _open;

    public ChatsView()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: chat list
        var left = new DockPanel();
        var head = new DockPanel { Margin = new Thickness(20, 22, 16, 12) };
        var newChat = Ui.IconButton("\uE70F", "New chat or group", (_, _) => NewChat(), "SoftIconButton");
        DockPanel.SetDock(newChat, Dock.Right);
        head.Children.Add(newChat);
        var title = new TextBlock { Text = "Chats", VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(StyleProperty, "PageTitle");
        head.Children.Add(title);
        DockPanel.SetDock(head, Dock.Top);
        left.Children.Add(head);
        _filter.Margin = new Thickness(16, 0, 16, 10);
        _filter.TextChanged += (_, _) => FillList();
        DockPanel.SetDock(_filter, Dock.Top);
        left.Children.Add(_filter);
        _list.Margin = new Thickness(8, 0, 8, 12);
        left.Children.Add(Ui.Scroll(_list));
        var leftBorder = new Border { Child = left, BorderThickness = new Thickness(0, 0, 1, 0) };
        leftBorder.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        leftBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        grid.Children.Add(leftBorder);

        Grid.SetColumn(_pane, 1);
        grid.Children.Add(_pane);
        Content = grid;
    }

    protected override void Attach()
    {
        Listen(() => C.ConversationsChanged += FillList, () => C.ConversationsChanged -= FillList);
        Listen(() => C.PresenceChanged += OnPresence, () => C.PresenceChanged -= OnPresence);
        Listen(() => C.MessageArrived += OnMessage, () => C.MessageArrived -= OnMessage);
        Listen(() => C.MessageEdited += OnEdited, () => C.MessageEdited -= OnEdited);
        Listen(() => C.MessageDeleted += OnDeleted, () => C.MessageDeleted -= OnDeleted);
        Listen(() => C.Typing += OnTyping, () => C.Typing -= OnTyping);
        Listen(() => C.ReadChanged += OnRead, () => C.ReadChanged -= OnRead);
        FillList();
        if (_open == null)
        {
            var first = _lastOpen != null && C.Conversations.ContainsKey(_lastOpen) ? _lastOpen : Sorted().FirstOrDefault()?.Id;
            if (first != null) Select(first); else ShowEmpty();
        }
    }

    private void OnPresence(UserCard _) { FillList(); _open?.UpdateHeader(); }
    private void OnMessage(MessageEnvelope m) { if (_open?.Conv.Id == m.ConversationId) _ = _open.AddAsync(m); }
    private void OnEdited(MessageEnvelope m) { if (_open?.Conv.Id == m.ConversationId) _ = _open.ReplaceAsync(m); }
    private void OnDeleted(string conv, string id) { if (_open?.Conv.Id == conv) _open.MarkDeleted(id); }
    private void OnTyping(string conv, string who) { if (_open?.Conv.Id == conv && who != C.Username) _open.ShowTyping(who); }
    private void OnRead(string conv, string who, long seq) { if (_open?.Conv.Id == conv) _open.UpdateReceipts(); }

    public bool IsShowing(string conversationId) => _open?.Conv.Id == conversationId && IsVisible;
    public void MarkReadIfVisible() => _ = _open?.MarkReadAsync();

    private static IEnumerable<ConversationSummary> Sorted() => C.Conversations.Values
        .Where(c => c.Kind != ConversationKind.Meeting || c.LastAt != null)
        .OrderByDescending(c => c.LastAt ?? c.CreatedAt);

    private void FillList()
    {
        _list.Children.Clear();
        if (!C.IsSignedIn) return;
        string q = _filter.Text.Trim();
        var convs = Sorted().Where(c => q.Length == 0 || C.TitleOf(c).Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        foreach (var conv in convs) _list.Children.Add(ListRow(conv));
        if (convs.Count == 0)
        {
            var m = Ui.Muted(q.Length > 0 ? "No chats match that." : "No chats yet. Start one with the pencil button, or from Contacts.", 13, wrap: true);
            m.Margin = new Thickness(12, 10, 12, 0);
            _list.Children.Add(m);
        }
        if (_open != null && C.Conversations.TryGetValue(_open.Conv.Id, out var fresh)) _open.Refresh(fresh);
        else if (_open != null) { _open = null; ShowEmpty(); }
    }

    private Button ListRow(ConversationSummary conv)
    {
        var other = C.OtherPerson(conv);
        string title = C.TitleOf(conv);
        var row = new DockPanel();
        FrameworkElement av = other != null ? Ui.Avatar(other.Username, other.DisplayName, 42, other.Presence) : GroupAvatar(conv, 42);
        av.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(av, Dock.Left);
        row.Children.Add(av);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (conv.LastAt is DateTime at)
        {
            var t = Ui.Muted(Ui.When(at), 11.5);
            t.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(t);
        }
        if (conv.Unread > 0 && !conv.Muted)
        {
            var b = Ui.Badge(conv.Unread);
            b.HorizontalAlignment = HorizontalAlignment.Right;
            b.Margin = new Thickness(0, 4, 0, 0);
            right.Children.Add(b);
        }
        else if (conv.Muted)
        {
            var mi = Ui.Icon("\uE74F", 12, "Brush.TextMuted");
            mi.HorizontalAlignment = HorizontalAlignment.Right;
            mi.Margin = new Thickness(0, 4, 0, 0);
            mi.ToolTip = "Muted";
            right.Children.Add(mi);
        }
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);

        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(Ui.Text(title, 14, conv.Unread > 0 ? FontWeights.Bold : FontWeights.SemiBold));
        string sub = conv.LastSender == null ? (conv.Kind == ConversationKind.Direct ? "Say hello 👋" : $"{conv.Members.Count} people")
            : PreviewCache.TryGetValue(conv.Id, out var p) && p.Seq == conv.LastSeq ? p.Text
            : conv.LastSender == C.Username ? "You sent a message" : $"{RingClient.FirstName(C.DisplayName(conv.LastSender))} sent a message";
        if (CallManager.IsInCall(conv.Id)) sub = "In a call now";
        var subText = Ui.Muted(sub, 12.5);
        if (conv.Unread > 0) subText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        names.Children.Add(subText);
        row.Children.Add(names);
        var button = Ui.Row(row, () => Select(conv.Id), selected: _open?.Conv.Id == conv.Id);
        button.ContextMenu = Ui.Menu(
            (conv.Muted ? "Unmute" : "Mute notifications", () => _ = Ui.Try(async () => { C.Conversations[conv.Id] = await C.Api!.MuteAsync(conv.Id, !conv.Muted); FillList(); })),
            ("Voice call", () => _ = Ui.Try(() => CallManager.StartAsync(conv, false))),
            ("Video call", () => _ = Ui.Try(() => CallManager.StartAsync(conv, true))));
        return button;
    }

    /// <summary>Last-message previews, decrypted as messages are seen (the server only knows that something was sent).</summary>
    public static readonly Dictionary<string, (long Seq, string Text)> PreviewCache = [];

    public static FrameworkElement GroupAvatar(ConversationSummary conv, double size)
    {
        var others = conv.Members.Where(m => m.Username != C.Username).Take(2).ToList();
        if (others.Count < 2)
        {
            var g = new Grid { Width = size, Height = size };
            var e = new System.Windows.Shapes.Ellipse();
            e.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Brush.AccentSoft");
            g.Children.Add(e);
            g.Children.Add(Ui.Icon(conv.Kind == ConversationKind.Meeting ? "\uE714" : "\uE716", size * 0.42, "Brush.AccentInk"));
            return g;
        }
        var grid = new Grid { Width = size, Height = size };
        var a = Ui.Avatar(others[0].Username, others[0].DisplayName, size * 0.68);
        a.HorizontalAlignment = HorizontalAlignment.Left; a.VerticalAlignment = VerticalAlignment.Top;
        var b = Ui.Avatar(others[1].Username, others[1].DisplayName, size * 0.68);
        b.HorizontalAlignment = HorizontalAlignment.Right; b.VerticalAlignment = VerticalAlignment.Bottom;
        grid.Children.Add(a);
        grid.Children.Add(b);
        return grid;
    }

    public void Select(string conversationId)
    {
        if (!C.Conversations.TryGetValue(conversationId, out var conv)) return;
        _lastOpen = conversationId;
        _open = new ConversationPane(conv);
        _pane.Content = _open;
        FillList();
    }

    private void ShowEmpty()
    {
        _pane.Content = C.IsSignedIn
            ? Ui.Empty("\uE8BD", "Your chats", "Pick a chat on the left, or start a new one. Messages, photos and files are end-to-end encrypted.",
                Ui.Button("New chat", (_, _) => NewChat(), "PrimaryButton", "\uE70F"))
            : Ui.Empty("\uE8BD", "Your chats", "Sign in to see your chats.");
    }

    private async void NewChat()
    {
        var people = PeoplePicker.Pick("New chat", "Pick one person to chat with, or several to make a group.", "Start chat");
        if (people == null || people.Count == 0) return;
        string? title = null;
        if (people.Count > 1)
        {
            title = Dialog.Prompt("Name the group", "Give the group a name everyone will see, like Family. You can leave it empty.", "", "Create group", 80);
            if (title == null) return;
            if (title.Length == 0) title = null;
        }
        await Ui.Try(async () =>
        {
            var conv = people.Count == 1 ? await C.DirectChatAsync(people[0]) : await C.GroupAsync(people, title);
            Select(conv.Id);
        });
    }

    public override bool Search(string text)
    {
        _filter.Text = text;
        return true;
    }
}

/// <summary>One open conversation: header with call buttons, the messages, and the message box.</summary>
public sealed class ConversationPane : UserControl
{
    private static RingClient C => RingClient.Current;
    private static readonly string[] Reactions = ["👍", "❤️", "😂", "😮", "😢", "🙏"];

    public ConversationSummary Conv { get; private set; }

    private sealed class Item
    {
        public required MessageEnvelope Env;
        public MessageBody? Body;
        public FrameworkElement? View;
    }

    private readonly Dictionary<string, Item> _items = [];
    private readonly List<Item> _order = [];
    private readonly Dictionary<string, Dictionary<string, string>> _reactions = []; // message id → user → emoji
    private readonly StackPanel _messages = new() { Margin = new Thickness(24, 16, 24, 10) };
    private readonly ScrollViewer _scroll;
    private readonly TextBox _box = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxLength = 20000 };
    private readonly DockPanel _header = new();
    private readonly TextBlock _typing = Ui.Muted("", 12);
    private readonly Border _replyBar = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(12, 8, 8, 8), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(8) };
    private readonly TextBlock _replyText = Ui.Muted("", 12.5);
    private readonly Button _older;
    private string? _replyTo;
    private string? _editing;
    private bool _more, _loading;
    private DateTime _lastTypingSent;
    private readonly DispatcherTimer _typingTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Dictionary<string, DateTime> _typers = [];

    public ConversationPane(ConversationSummary conv)
    {
        Conv = conv;
        Focusable = false;
        var root = new DockPanel();
        SetResourceReference(BackgroundProperty, "Brush.ChatBg");

        // Header
        var headBorder = new Border { Child = _header, Padding = new Thickness(24, 14, 18, 14), BorderThickness = new Thickness(0, 0, 0, 1) };
        headBorder.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        headBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        DockPanel.SetDock(headBorder, Dock.Top);
        root.Children.Add(headBorder);

        // Composer
        var composer = new StackPanel { Margin = new Thickness(24, 6, 24, 18) };
        _replyBar.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        var replyDock = new DockPanel();
        var cancelReply = Ui.IconButton("\uE711", "Cancel", (_, _) => CancelReply());
        cancelReply.Width = 28; cancelReply.Height = 28;
        DockPanel.SetDock(cancelReply, Dock.Right);
        replyDock.Children.Add(cancelReply);
        var bar = new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 0, 10, 0) };
        bar.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
        DockPanel.SetDock(bar, Dock.Left);
        replyDock.Children.Add(bar);
        _replyText.VerticalAlignment = VerticalAlignment.Center;
        replyDock.Children.Add(_replyText);
        _replyBar.Child = replyDock;
        composer.Children.Add(_replyBar);
        _typing.Margin = new Thickness(4, 0, 0, 4);
        _typing.Visibility = Visibility.Collapsed;
        composer.Children.Add(_typing);

        var boxRow = new DockPanel();
        var attach = Ui.IconButton("\uE723", "Send a photo or file", (_, _) => _ = PickFileAsync());
        DockPanel.SetDock(attach, Dock.Left);
        attach.VerticalAlignment = VerticalAlignment.Bottom;
        boxRow.Children.Add(attach);
        var emoji = Ui.IconButton("\uE76E", "Emoji", (s, ev) => EmojiMenu((FrameworkElement)s));
        DockPanel.SetDock(emoji, Dock.Left);
        emoji.VerticalAlignment = VerticalAlignment.Bottom;
        boxRow.Children.Add(emoji);
        var send = Ui.IconButton("\uE724", "Send (Enter)", (_, _) => _ = SendAsync(), "AccentIconButton");
        DockPanel.SetDock(send, Dock.Right);
        send.VerticalAlignment = VerticalAlignment.Bottom;
        send.Margin = new Thickness(8, 0, 0, 0);
        boxRow.Children.Add(send);
        _box.SetResourceReference(StyleProperty, "Input");
        _box.Tag = "Type a message";
        _box.VerticalContentAlignment = VerticalAlignment.Center;
        _box.Margin = new Thickness(6, 0, 0, 0);
        _box.PreviewKeyDown += Box_KeyDown;
        _box.TextChanged += (_, _) => _ = TypingAsync();
        System.Windows.Automation.AutomationProperties.SetName(_box, "Message");
        boxRow.Children.Add(_box);
        composer.Children.Add(boxRow);
        DockPanel.SetDock(composer, Dock.Bottom);
        root.Children.Add(composer);

        // Messages
        _older = Ui.Button("Show earlier messages", (_, _) => _ = LoadOlderAsync(), "GhostButton");
        _older.HorizontalAlignment = HorizontalAlignment.Center;
        _older.Margin = new Thickness(0, 0, 0, 10);
        _older.Visibility = Visibility.Collapsed;
        var wrap = new StackPanel();
        wrap.Children.Add(_older);
        wrap.Children.Add(_messages);
        _scroll = Ui.Scroll(wrap);
        _scroll.ScrollChanged += (_, e) => { if (e.VerticalOffset < 40 && e.VerticalChange < 0 && _more) _ = LoadOlderAsync(); };
        root.Children.Add(_scroll);

        AllowDrop = true;
        Drop += async (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
                foreach (var f in files.Take(10)) await SendFileAsync(f);
        };
        Content = root;

        _typingTimer.Tick += (_, _) => UpdateTyping();
        UpdateHeader();
        Loaded += async (_, _) => { _box.Focus(); await LoadAsync(); };
        Unloaded += (_, _) => _typingTimer.Stop();
    }

    public void Refresh(ConversationSummary fresh)
    {
        bool members = fresh.Members.Count != Conv.Members.Count || fresh.Epoch != Conv.Epoch;
        Conv = fresh;
        UpdateHeader();
        UpdateReceipts();
        if (members) _ = MarkReadAsync();
    }

    // ----- Header -----

    public void UpdateHeader()
    {
        _header.Children.Clear();
        var other = C.OtherPerson(Conv);
        string title = C.TitleOf(Conv);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(Ui.IconButton("\uE717", "Voice call", (_, _) => _ = Ui.Try(() => CallManager.StartAsync(Conv, false))));
        buttons.Children.Add(Ui.IconButton("\uE714", "Video call", (_, _) => _ = Ui.Try(() => CallManager.StartAsync(Conv, true))));
        var more = Ui.IconButton("\uE712", "More", (s, ev) => Ui.ShowMenu((FrameworkElement)s, MoreMenu()));
        buttons.Children.Add(more);
        DockPanel.SetDock(buttons, Dock.Right);
        _header.Children.Add(buttons);

        FrameworkElement av = other != null ? Ui.Avatar(other.Username, other.DisplayName, 40, other.Presence) : ChatsView.GroupAvatar(Conv, 40);
        av.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(av, Dock.Left);
        _header.Children.Add(av);
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(Ui.Text(title, 16, FontWeights.SemiBold));
        string sub = other != null
            ? (string.IsNullOrEmpty(other.StatusMessage) ? Ui.LastSeen(other) : $"{Ui.LastSeen(other)} · {other.StatusMessage}")
            : $"{Conv.Members.Count} people · " + string.Join(", ", Conv.Members.Select(m => m.Username == C.Username ? "You" : RingClient.FirstName(C.DisplayName(m.Username, m.DisplayName))).Take(6));
        names.Children.Add(Ui.Muted(sub, 12.5));
        _header.Children.Add(names);
    }

    private ContextMenu MoreMenu()
    {
        var items = new List<(string, Action?)>();
        var other = C.OtherPerson(Conv);
        if (Conv.Kind != ConversationKind.Direct)
        {
            items.Add(("Rename group…", () => _ = RenameAsync()));
            items.Add(("Add people…", () => _ = AddPeopleAsync()));
            items.Add(("People in this group", ShowMembers));
        }
        items.Add((Conv.Muted ? "Unmute notifications" : "Mute notifications", () => _ = Ui.Try(async () =>
        {
            Conv = await C.Api!.MuteAsync(Conv.Id, !Conv.Muted);
            C.Conversations[Conv.Id] = Conv;
            MainWindow.Instance?.UpdateBadges();
            Toaster.Show(Conv.Muted ? "Muted. You won't get pop-ups for this chat." : "Unmuted.");
        })));
        items.Add(("Verify encryption…", ShowSafetyNumber));
        items.Add(("-", null));
        if (other != null)
            items.Add(($"Block {RingClient.FirstName(other.DisplayName)}…", () => _ = BlockAsync(other)));
        else
            items.Add(("Leave group…", () => _ = LeaveAsync()));
        return Ui.Menu([.. items]);
    }

    private async Task RenameAsync()
    {
        var name = Dialog.Prompt("Rename group", "Everyone in the group sees the new name. Leave it empty to show members' names.", C.TitleOf(Conv), "Rename", 80);
        if (name == null) return;
        await Ui.Try(async () =>
        {
            Conv = await C.Keys!.RenameAsync(Conv, name.Length == 0 ? null : name);
            C.Conversations[Conv.Id] = Conv;
            C.SetTitleCache(Conv.Id, name.Length == 0 ? null : name);
            UpdateHeader();
        });
    }

    private async Task AddPeopleAsync()
    {
        var people = PeoplePicker.Pick("Add people", "They'll see messages from now on.", "Add", Conv.Members.Select(m => m.Username));
        if (people == null || people.Count == 0) return;
        await Ui.Try(async () =>
        {
            Conv = await C.Keys!.ChangeMembersAsync(Conv, people, null);
            C.Conversations[Conv.Id] = Conv;
            UpdateHeader();
        }, people.Count == 1 ? $"Added {people[0].DisplayName}." : $"Added {people.Count} people.");
    }

    private void ShowMembers()
    {
        var sp = new StackPanel();
        bool iAmAdmin = Conv.Members.FirstOrDefault(m => m.Username == C.Username)?.Role == "owner";
        Dialog? d = null;
        foreach (var m in Conv.Members.OrderBy(m => m.Username != C.Username).ThenBy(m => m.DisplayName))
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var p = C.Person(m.Username);
            var av = Ui.Avatar(m.Username, C.DisplayName(m.Username, m.DisplayName), 34, p?.Presence);
            av.Margin = new Thickness(0, 0, 12, 0);
            DockPanel.SetDock(av, Dock.Left);
            row.Children.Add(av);
            if (iAmAdmin && m.Username != C.Username)
            {
                var remove = Ui.Button("Remove", async (_, _) =>
                {
                    if (!Dialog.Ask("Remove from group?", $"{m.DisplayName} won't see new messages in this group.", "Remove", danger: true)) return;
                    if (await Ui.Try(async () => { Conv = await C.Keys!.ChangeMembersAsync(Conv, null, [m.Username]); C.Conversations[Conv.Id] = Conv; UpdateHeader(); }, $"Removed {m.DisplayName}."))
                        d?.Close();
                }, "LinkButton");
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
            }
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(Ui.Text(m.Username == C.Username ? "You" : C.DisplayName(m.Username, m.DisplayName), 13.5, FontWeights.SemiBold));
            names.Children.Add(Ui.Muted(m.Role == "owner" ? $"{m.Username} · Group owner" : m.Username, 12));
            row.Children.Add(names);
            sp.Children.Add(row);
        }
        d = new Dialog($"People in {C.TitleOf(Conv)}", 440) { Body = new ScrollViewer { Content = sp, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        d.AddButton("Close", isDefault: true, result: true);
        d.ShowDialog();
    }

    private void ShowSafetyNumber()
    {
        var sp = new StackPanel();
        var m = Dialog.Message("Everything in this chat is locked with keys only the people in it have. To be sure no one is in the middle, compare these numbers with each person (in person or on a call). If they match, you're talking to the right people.");
        m.Margin = new Thickness(0, 0, 0, 14);
        sp.Children.Add(m);
        foreach (var mem in Conv.Members.Where(x => x.Username != C.Username))
        {
            sp.Children.Add(Ui.Text(C.DisplayName(mem.Username, mem.DisplayName), 13.5, FontWeights.SemiBold));
            var num = new TextBlock
            {
                Text = E2E.SafetyNumber(C.Me!.IdentityPublic, mem.IdentityKey), FontFamily = new FontFamily("Consolas"), FontSize = 15,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 14),
            };
            sp.Children.Add(num);
        }
        var d = new Dialog("Verify encryption", 480) { Body = sp };
        d.AddButton("Close", isDefault: true, result: true);
        d.ShowDialog();
    }

    private async Task BlockAsync(UserCard other)
    {
        if (!Dialog.Ask($"Block {other.DisplayName}?", "They won't be able to message or call you, and they'll be removed from your contacts. You can unblock them in Settings.", "Block", danger: true)) return;
        await Ui.Try(async () => { await C.Api!.BlockAsync(other.Username); await C.RefreshContactsAsync(); }, $"Blocked {other.DisplayName}.");
    }

    private async Task LeaveAsync()
    {
        if (!Dialog.Ask("Leave this group?", "You won't get its messages anymore. Someone in the group can add you back.", "Leave", danger: true)) return;
        await Ui.Try(async () =>
        {
            await C.Api!.LeaveConversationAsync(Conv.Id);
            C.Conversations.Remove(Conv.Id);
            await C.RefreshAllAsync();
        }, "You left the group.");
    }

    // ----- Loading messages -----

    private async Task LoadAsync()
    {
        if (C.Api == null) return;
        _loading = true;
        try
        {
            var page = await C.Api.MessagesAsync(Conv.Id, before: Conv.LastSeq + 1, limit: 60);
            _more = page.More;
            _older.Visibility = _more ? Visibility.Visible : Visibility.Collapsed;
            var list = page.Messages.OrderBy(m => m.Seq).ToList();
            foreach (var m in list) await IngestAsync(m);
            Render();
            ScrollToEnd();
            await MarkReadAsync();
            if (list.Count == 0) ShowHello();
        }
        catch (SyncApiException e) { Toaster.Show(e.Message); }
        finally { _loading = false; }
    }

    private void ShowHello()
    {
        if (_order.Count > 0) return;
        _messages.Children.Clear();
        var other = C.OtherPerson(Conv);
        _messages.Children.Add(Ui.Empty("\uE8BD", other != null ? $"Say hi to {RingRingName(other)}" : $"Welcome to {C.TitleOf(Conv)}",
            "Messages, photos, files and calls here are end-to-end encrypted. Only the people in this chat can see them."));
    }

    private static string RingRingName(UserCard u) => RingClient.FirstName(u.DisplayName);

    private async Task LoadOlderAsync()
    {
        if (_loading || !_more || C.Api == null || _order.Count == 0) return;
        _loading = true;
        try
        {
            double fromBottom = _scroll.ExtentHeight - _scroll.VerticalOffset;
            var page = await C.Api.MessagesAsync(Conv.Id, before: _order[0].Env.Seq, limit: 60);
            _more = page.More;
            _older.Visibility = _more ? Visibility.Visible : Visibility.Collapsed;
            foreach (var m in page.Messages.OrderBy(m => m.Seq)) await IngestAsync(m, prepend: true);
            Render();
            _scroll.UpdateLayout();
            _scroll.ScrollToVerticalOffset(_scroll.ExtentHeight - fromBottom);
        }
        catch (SyncApiException e) { Toaster.Show(e.Message); }
        finally { _loading = false; }
    }

    /// <summary>Decrypts a message and files it (reactions attach to the message they're for).</summary>
    private async Task<Item?> IngestAsync(MessageEnvelope env, bool prepend = false)
    {
        if (_items.ContainsKey(env.Id)) return null;
        MessageBody? body = null;
        if (!env.Deleted)
            try { body = await C.Keys!.OpenAsync(Conv, env); }
            catch (Exception e) when (e is SyncApiException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException) { body = null; }
        if (body?.Type == BodyType.Reaction && body.ReplyTo != null)
        {
            if (!_reactions.TryGetValue(body.ReplyTo, out var r)) _reactions[body.ReplyTo] = r = [];
            if (string.IsNullOrEmpty(body.Reaction)) r.Remove(env.Sender); else r[env.Sender] = body.Reaction;
            _items[env.Id] = new Item { Env = env, Body = body };
            return null;
        }
        var item = new Item { Env = env, Body = body };
        _items[env.Id] = item;
        if (prepend) _order.Insert(_order.FindIndex(i => i.Env.Seq > env.Seq) is int at and >= 0 ? at : _order.Count, item);
        else _order.Add(item);
        if (!prepend && env.Seq >= Conv.LastSeq && body != null)
            ChatsView.PreviewCache[Conv.Id] = (env.Seq, Preview(env, body));
        return item;
    }

    private static string Preview(MessageEnvelope env, MessageBody body)
    {
        string text = MainWindow.Describe(body, env.Kind);
        return env.Sender == C.Username ? "You: " + text : text;
    }

    public async Task AddAsync(MessageEnvelope env)
    {
        if (_items.ContainsKey(env.Id)) return;
        bool atBottom = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 60;
        var item = await IngestAsync(env);
        if (item == null) { if (_reactions.Count > 0) Render(); return; }
        if (_order.Count == 1) _messages.Children.Clear();
        _typers.Remove(env.Sender);
        UpdateTyping();
        Render();
        if (atBottom || env.Sender == C.Username) ScrollToEnd();
        await MarkReadAsync();
    }

    public async Task ReplaceAsync(MessageEnvelope env)
    {
        if (!_items.TryGetValue(env.Id, out var item)) return;
        item.Env = env;
        try { item.Body = env.Deleted ? null : await C.Keys!.OpenAsync(Conv, env); } catch (Exception e) when (e is SyncApiException or System.Security.Cryptography.CryptographicException) { }
        Render();
    }

    public void MarkDeleted(string id)
    {
        if (!_items.TryGetValue(id, out var item)) return;
        item.Env = item.Env with { Deleted = true, Payload = null };
        item.Body = null;
        Render();
    }

    public async Task MarkReadAsync()
    {
        if (C.Api == null || !IsVisible || !Notifier.AppInFront) return;
        long last = _order.Count > 0 ? Math.Max(_order[^1].Env.Seq, _items.Values.Max(i => i.Env.Seq)) : Conv.LastSeq;
        if (last <= Conv.ReadSeq) return;
        try
        {
            await C.Api.MarkReadAsync(Conv.Id, last);
            Conv = Conv with { ReadSeq = last, Unread = 0 };
            C.Conversations[Conv.Id] = Conv;
            MainWindow.Instance?.UpdateBadges();
        }
        catch (SyncApiException) { /* try again next time */ }
    }

    private void ScrollToEnd() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _scroll.ScrollToEnd());

    // ----- Drawing messages -----

    private void Render()
    {
        if (_order.Count == 0) { ShowHello(); return; }
        _messages.Children.Clear();
        DateTime? lastDay = null;
        string? lastSender = null;
        DateTime lastAt = DateTime.MinValue;
        long myLastSeq = _order.LastOrDefault(i => i.Env.Sender == C.Username && !i.Env.Deleted)?.Env.Seq ?? -1;
        foreach (var item in _order)
        {
            var at = item.Env.SentAt.ToLocalTime();
            if (lastDay != at.Date)
            {
                var day = Ui.Muted(Ui.DayHeading(item.Env.SentAt), 12);
                day.HorizontalAlignment = HorizontalAlignment.Center;
                day.Margin = new Thickness(0, 14, 0, 8);
                day.FontWeight = FontWeights.SemiBold;
                _messages.Children.Add(day);
                lastDay = at.Date;
                lastSender = null;
            }
            bool grouped = lastSender == item.Env.Sender && (at - lastAt).TotalMinutes < 5;
            item.View = Bubble(item, grouped, item.Env.Seq == myLastSeq);
            _messages.Children.Add(item.View);
            lastSender = item.Env.Sender;
            lastAt = at;
        }
    }

    public void UpdateReceipts() { if (_order.Count > 0) Render(); }

    private FrameworkElement Bubble(Item item, bool grouped, bool myLast)
    {
        var env = item.Env;
        bool mine = env.Sender == C.Username;
        var outer = new DockPanel { Margin = new Thickness(0, grouped ? 2 : 10, 0, 0), LastChildFill = false };
        var col = new StackPanel { MaxWidth = 520, HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };

        if (!mine)
        {
            var avSlot = new Border { Width = 34, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            if (!grouped) avSlot.Child = Ui.Avatar(env.Sender, C.DisplayName(env.Sender), 34);
            DockPanel.SetDock(avSlot, Dock.Left);
            outer.Children.Add(avSlot);
            if (!grouped)
            {
                var who = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 3) };
                who.Children.Add(Ui.Text(C.DisplayName(env.Sender), 12.5, FontWeights.SemiBold));
                var t = Ui.Muted("  " + Ui.Time(env.SentAt), 11.5);
                who.Children.Add(t);
                col.Children.Add(who);
            }
        }
        DockPanel.SetDock(col, mine ? Dock.Right : Dock.Left);

        var bubble = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(13, 8, 13, 8), HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        if (mine) bubble.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
        else
        {
            bubble.SetResourceReference(Border.BackgroundProperty, "Brush.BubbleIn");
            bubble.SetResourceReference(Border.BorderBrushProperty, "Brush.BubbleInBorder");
            bubble.BorderThickness = new Thickness(1);
        }
        string fg = mine ? "Brush.AccentText" : "Brush.Text";
        var content = new StackPanel();
        var body = item.Body;

        if (body?.ReplyTo != null && _items.TryGetValue(body.ReplyTo, out var quoted))
        {
            var q = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(8, 2, 0, 2), Margin = new Thickness(0, 0, 0, 6), Opacity = 0.85 };
            q.SetResourceReference(Border.BorderBrushProperty, mine ? "Brush.AccentText" : "Brush.Accent");
            var qs = new StackPanel();
            qs.Children.Add(Ui.Text(C.DisplayName(quoted.Env.Sender), 11.5, FontWeights.SemiBold, fg));
            qs.Children.Add(Ui.Text(quoted.Env.Deleted ? "Deleted message" : MainWindow.Describe(quoted.Body, quoted.Env.Kind), 12, null, fg));
            q.Child = qs;
            content.Children.Add(q);
        }

        if (env.Deleted)
        {
            var t = Ui.Text("This message was deleted", 13.5, null, fg);
            t.FontStyle = FontStyles.Italic;
            t.Opacity = 0.75;
            content.Children.Add(t);
        }
        else if (body == null)
        {
            var t = Ui.Text("This message can't be opened on this device.", 13.5, null, fg, wrap: true);
            t.FontStyle = FontStyles.Italic;
            content.Children.Add(t);
        }
        else if (env.Kind == MessageKind.Voicemail || body.Type == BodyType.Voicemail)
            content.Children.Add(MediaCard(body.File!, fg, true));
        else if (body.Type == BodyType.Image && body.File != null)
        {
            bubble.Padding = new Thickness(4);
            content.Children.Add(ImageView(body.File));
            if (!string.IsNullOrEmpty(body.Text)) { var cap = Ui.Text(body.Text, 13.5, null, fg, wrap: true); cap.Margin = new Thickness(9, 6, 9, 4); content.Children.Add(cap); }
        }
        else if (body.Type == BodyType.File && body.File != null)
            content.Children.Add(body.File.Mime.StartsWith("audio/") || body.File.Mime.StartsWith("video/") ? MediaCard(body.File, fg, false) : FileCard(body.File, fg));
        else
            content.Children.Add(TextWithLinks(body.Text ?? "", fg));

        if (env.EditedAt != null && !env.Deleted)
        {
            var ed = Ui.Text("edited", 10.5, null, fg);
            ed.Opacity = 0.7;
            ed.HorizontalAlignment = HorizontalAlignment.Right;
            content.Children.Add(ed);
        }
        bubble.Child = content;
        bubble.ToolTip = at(env);
        col.Children.Add(bubble);

        // Reactions
        if (_reactions.TryGetValue(env.Id, out var reacts) && reacts.Count > 0)
        {
            var rp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new Thickness(4, 3, 4, 0) };
            foreach (var g in reacts.GroupBy(r => r.Value))
            {
                var pill = Ui.Pill($"{g.Key} {g.Count()}", g.Any(r => r.Key == C.Username) ? "Brush.AccentSoft" : "Brush.SurfaceAlt", "Brush.Text");
                pill.Margin = new Thickness(0, 0, 4, 0);
                pill.ToolTip = string.Join(", ", g.Select(r => r.Key == C.Username ? "You" : C.DisplayName(r.Key)));
                string emoji = g.Key;
                pill.Cursor = Cursors.Hand;
                pill.MouseLeftButtonUp += (_, _) => _ = ReactAsync(env.Id, emoji);
                rp.Children.Add(pill);
            }
            col.Children.Add(rp);
        }

        // Seen / sent
        if (mine && myLast)
        {
            var readers = Conv.Members.Where(m => m.Username != C.Username && m.ReadSeq >= env.Seq).ToList();
            string state = readers.Count == 0 ? $"Sent {Ui.Time(env.SentAt)}"
                : Conv.Kind == ConversationKind.Direct ? "Seen"
                : readers.Count == Conv.Members.Count - 1 ? "Seen by everyone" : $"Seen by {string.Join(", ", readers.Select(r => RingClient.FirstName(C.DisplayName(r.Username, r.DisplayName))).Take(4))}";
            var s = Ui.Muted(state, 11);
            s.HorizontalAlignment = HorizontalAlignment.Right;
            s.Margin = new Thickness(0, 3, 4, 0);
            col.Children.Add(s);
        }

        outer.Children.Add(col);
        if (!env.Deleted && body != null) outer.ContextMenu = MessageMenu(item);
        return outer;

        static string at(MessageEnvelope e) => e.SentAt.ToLocalTime().ToString("dddd, MMMM d, yyyy h:mm tt");
    }

    private static FrameworkElement TextWithLinks(string text, string fg)
    {
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20 };
        tb.SetResourceReference(TextBlock.ForegroundProperty, fg);
        // Emoji-only messages are shown bigger
        if (text.Length <= 8 && text.Trim().Length > 0 && text.All(ch => char.IsSurrogate(ch) || ch > 0x2000 || char.IsWhiteSpace(ch))) tb.FontSize = 30;
        int i = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"https?://[^\s<>""]+"))
        {
            if (m.Index > i) tb.Inlines.Add(text[i..m.Index]);
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(m.Value));
            link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, fg);
            string url = m.Value;
            link.Click += (_, _) =>
            {
                if (Dialog.Ask("Open this link?", url, "Open"))
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no browser */ }
            };
            tb.Inlines.Add(link);
            i = m.Index + m.Length;
        }
        if (i < text.Length) tb.Inlines.Add(text[i..]);
        return tb;
    }

    private FrameworkElement ImageView(FileRef file)
    {
        var img = new Image { MaxWidth = 320, MaxHeight = 320, Stretch = Stretch.Uniform, Cursor = Cursors.Hand, ToolTip = file.Name };
        var holder = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, MinWidth = 120, MinHeight = 80, Child = img };
        holder.SetResourceReference(Border.BackgroundProperty, "Brush.Skeleton");
        _ = Load();
        img.MouseLeftButtonUp += (_, _) => _ = Files.OpenAsync(file);
        return holder;

        async Task Load()
        {
            try
            {
                var bytes = await Files.GetAsync(file);
                img.Source = Ui.ImageFrom(bytes, 640);
                holder.Background = null;
            }
            catch (Exception e) when (e is SyncApiException or System.Security.Cryptography.CryptographicException) { holder.Child = Ui.Muted("Photo unavailable", 12); }
        }
    }

    private static FrameworkElement FileCard(FileRef file, string fg)
    {
        var dock = new DockPanel { MinWidth = 220, Cursor = Cursors.Hand };
        var icon = Ui.Icon("\uE8A5", 26, fg);
        icon.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);
        var dl = Ui.Icon("\uE896", 16, fg);
        dl.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(dl, Dock.Right);
        dock.Children.Add(dl);
        var names = new StackPanel();
        names.Children.Add(Ui.Text(file.Name, 13.5, FontWeights.SemiBold, fg));
        var size = Ui.Text(Ui.Size(file.Size), 12, null, fg);
        size.Opacity = 0.8;
        names.Children.Add(size);
        dock.Children.Add(names);
        dock.ToolTip = "Click to open, right-click to save";
        dock.MouseLeftButtonUp += (_, _) => _ = Files.OpenAsync(file);
        return dock;
    }

    private static FrameworkElement MediaCard(FileRef file, string fg, bool voicemail)
    {
        var dock = new DockPanel { MinWidth = 220, Cursor = Cursors.Hand };
        var play = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Margin = new Thickness(0, 0, 10, 0), Child = Ui.Icon("\uE768", 15, "Brush.Accent") };
        play.Background = Brushes.White;
        DockPanel.SetDock(play, Dock.Left);
        dock.Children.Add(play);
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        string what = voicemail ? (file.Video ? "Video message" : "Voice message") : file.Name;
        names.Children.Add(Ui.Text(what, 13.5, FontWeights.SemiBold, fg));
        var sub = Ui.Text(file.DurationSeconds is int s ? $"{s / 60}:{s % 60:00}" : Ui.Size(file.Size), 12, null, fg);
        sub.Opacity = 0.8;
        names.Children.Add(sub);
        dock.Children.Add(names);
        dock.MouseLeftButtonUp += (_, _) => _ = MediaPlayerWindow.PlayAsync(file, what);
        return dock;
    }

    private ContextMenu MessageMenu(Item item)
    {
        var menu = new ContextMenu();
        var reactRow = new MenuItem { Header = "React" };
        foreach (var r in Reactions)
        {
            var mi = new MenuItem { Header = r };
            string emoji = r;
            mi.Click += (_, _) => _ = ReactAsync(item.Env.Id, emoji);
            reactRow.Items.Add(mi);
        }
        menu.Items.Add(reactRow);
        Add("Reply", () => StartReply(item));
        if (item.Body?.Type == BodyType.Text) Add("Copy text", () => { try { Clipboard.SetText(item.Body.Text ?? ""); } catch { /* clipboard busy */ } });
        if (item.Body?.File is { } f) Add("Save as…", () => _ = Files.SaveAsAsync(f));
        if (item.Env.Sender == C.Username)
        {
            if (item.Body?.Type == BodyType.Text) Add("Edit", () => StartEdit(item));
            menu.Items.Add(new Separator());
            Add("Delete for everyone", () => _ = DeleteAsync(item));
        }
        return menu;

        void Add(string text, Action a) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => a(); menu.Items.Add(mi); }
    }

    // ----- Actions -----

    private async Task ReactAsync(string messageId, string emoji)
    {
        bool same = _reactions.TryGetValue(messageId, out var r) && r.TryGetValue(C.Username, out var mine) && mine == emoji;
        await Ui.Try(async () => { await C.Keys!.SendAsync(Conv, new MessageBody(BodyType.Reaction, ReplyTo: messageId, Reaction: same ? "" : emoji)); });
    }

    private void StartReply(Item item)
    {
        _editing = null;
        _replyTo = item.Env.Id;
        _replyText.Text = $"Replying to {C.DisplayName(item.Env.Sender)}: {MainWindow.Describe(item.Body, item.Env.Kind)}";
        _replyBar.Visibility = Visibility.Visible;
        _box.Focus();
    }

    private void StartEdit(Item item)
    {
        _replyTo = null;
        _editing = item.Env.Id;
        _replyText.Text = "Editing message (Esc to cancel)";
        _replyBar.Visibility = Visibility.Visible;
        _box.Text = item.Body?.Text ?? "";
        _box.CaretIndex = _box.Text.Length;
        _box.Focus();
    }

    private void CancelReply()
    {
        if (_editing != null) _box.Clear();
        _replyTo = null;
        _editing = null;
        _replyBar.Visibility = Visibility.Collapsed;
    }

    private async Task DeleteAsync(Item item)
    {
        if (!Dialog.Ask("Delete this message?", "It's removed for everyone in the chat.", "Delete", danger: true)) return;
        await Ui.Try(async () => { await C.Api!.DeleteMessageAsync(Conv.Id, item.Env.Id); MarkDeleted(item.Env.Id); });
    }

    private void Box_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            _ = SendAsync();
        }
        else if (e.Key == Key.Escape && _replyBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CancelReply();
        }
        else if (e.Key == Key.Up && _box.Text.Length == 0)
        {
            var last = _order.LastOrDefault(i => i.Env.Sender == C.Username && !i.Env.Deleted && i.Body?.Type == BodyType.Text);
            if (last != null) { e.Handled = true; StartEdit(last); }
        }
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && Clipboard.ContainsImage())
        {
            e.Handled = true;
            _ = PasteImageAsync();
        }
    }

    private async Task SendAsync()
    {
        string text = _box.Text.Trim();
        if (text.Length == 0 || C.Keys == null) return;
        if (text.Length > Protocol.MaxMessageChars) { Toaster.Show("That message is too long."); return; }
        string? editing = _editing, replyTo = _replyTo;
        _box.Clear();
        CancelReply();
        if (editing != null)
        {
            await Ui.Try(async () =>
            {
                await C.Keys.EditAsync(Conv, editing, new MessageBody(BodyType.Text, Text: text, ReplyTo: _items.TryGetValue(editing, out var it) ? it.Body?.ReplyTo : null));
                if (_items.TryGetValue(editing, out var item)) { item.Body = item.Body! with { Text = text }; item.Env = item.Env with { EditedAt = DateTime.UtcNow }; Render(); }
            });
            return;
        }
        bool ok = await Ui.Try(async () =>
        {
            var (id, sent) = await C.Keys.SendTextAsync(Conv, text, replyTo);
            // Show it right away; the live event for it is ignored as a duplicate
            await AddLocalAsync(id, sent, new MessageBody(BodyType.Text, Text: text, ReplyTo: replyTo));
        });
        if (!ok) _box.Text = text;
    }

    private async Task AddLocalAsync(string id, SendMessageResponse sent, MessageBody body)
    {
        if (_items.ContainsKey(id)) return;
        var env = new MessageEnvelope(Conv.Id, sent.Seq, id, C.Username, Conv.Epoch, MessageKind.Message, null, sent.SentAt, null, false);
        var item = new Item { Env = env, Body = body };
        _items[id] = item;
        if (_order.Count == 0) _messages.Children.Clear();
        _order.Add(item);
        _order.Sort((a, b) => a.Env.Seq.CompareTo(b.Env.Seq));
        ChatsView.PreviewCache[Conv.Id] = (sent.Seq, Preview(env, body));
        Render();
        ScrollToEnd();
        await Task.CompletedTask;
    }

    private async Task TypingAsync()
    {
        if (C.Live == null || _box.Text.Length == 0 || (DateTime.UtcNow - _lastTypingSent).TotalSeconds < 3) return;
        _lastTypingSent = DateTime.UtcNow;
        await C.Live.SendTypingAsync(Conv.Id);
    }

    public void ShowTyping(string who)
    {
        _typers[who] = DateTime.UtcNow;
        UpdateTyping();
        _typingTimer.Start();
    }

    private void UpdateTyping()
    {
        foreach (var k in _typers.Where(t => (DateTime.UtcNow - t.Value).TotalSeconds > 6).Select(t => t.Key).ToList()) _typers.Remove(k);
        if (_typers.Count == 0) { _typing.Visibility = Visibility.Collapsed; _typingTimer.Stop(); return; }
        var names = _typers.Keys.Select(u => RingClient.FirstName(C.DisplayName(u))).ToList();
        _typing.Text = names.Count == 1 ? $"{names[0]} is typing…" : names.Count == 2 ? $"{names[0]} and {names[1]} are typing…" : "Several people are typing…";
        _typing.Visibility = Visibility.Visible;
    }

    private void EmojiMenu(FrameworkElement under)
    {
        var menu = new ContextMenu();
        var wrap = new WrapPanel { Width = 280 };
        foreach (var e in "😀 😂 😊 😍 🥰 😘 😎 🤔 😮 😢 😭 😡 👍 👎 👏 🙏 💪 🎉 ❤️ 🔥 ✨ 🎂 🎁 ☕ 🍕 🏠 🚗 ✈️ 📷 🎮 🐶 🐱".Split(' '))
        {
            var b = new Button { Content = e, FontSize = 20, Width = 40, Height = 40, ToolTip = e };
            b.SetResourceReference(StyleProperty, "IconButton");
            b.Click += (_, _) =>
            {
                int at = _box.CaretIndex;
                _box.Text = _box.Text.Insert(at, e);
                _box.CaretIndex = at + e.Length;
                menu.IsOpen = false;
                _box.Focus();
            };
            wrap.Children.Add(b);
        }
        menu.Items.Add(new MenuItem { Header = wrap, StaysOpenOnClick = true });
        Ui.ShowMenu(under, menu);
    }

    // ----- Files -----

    private async Task PickFileAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Send photos or files", Filter = "All files|*.*|Photos|*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.webp" };
        if (dlg.ShowDialog() != true) return;
        foreach (var f in dlg.FileNames.Take(10)) await SendFileAsync(f);
    }

    private async Task PasteImageAsync()
    {
        var img = Clipboard.GetImage();
        if (img == null) return;
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(img));
        using var ms = new MemoryStream();
        enc.Save(ms);
        await SendBytesAsync($"Pasted image {DateTime.Now:yyyy-MM-dd h.mm tt}.png", ms.ToArray());
    }

    private async Task SendFileAsync(string path)
    {
        FileInfo info;
        try { info = new FileInfo(path); } catch (Exception e) when (e is ArgumentException or IOException) { return; }
        if (!info.Exists) return;
        if (info.Length > Protocol.MaxBlobBytes) { Toaster.Show($"{info.Name} is too big. Files can be up to {Ui.Size(Protocol.MaxBlobBytes)}."); return; }
        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Toaster.Show(e.Message); return; }
        await SendBytesAsync(info.Name, bytes);
    }

    private async Task SendBytesAsync(string name, byte[] bytes)
    {
        if (C.Keys == null) return;
        string mime = Files.MimeFor(name);
        string type = mime.StartsWith("image/") && mime != "image/svg+xml" ? BodyType.Image : BodyType.File;
        Toaster.Show($"Sending {name}…");
        await Ui.Try(async () =>
        {
            var (id, file) = await C.Keys.SendFileAsync(Conv, name, mime, bytes, type);
            Files.Remember(file, bytes);
        });
    }
}
