using System.Windows;
using System.Windows.Controls;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Calls: calls going on right now, and your call history with call back.</summary>
public sealed class CallsView : RingPage
{
    private static RingClient C => RingClient.Current;
    private readonly StackPanel _body = new();
    private readonly List<CallInfo> _calls = [];
    private bool _more;
    private readonly Button _moreButton;
    private string _filter = "all";

    public CallsView()
    {
        var page = new StackPanel { Margin = new Thickness(32, 26, 32, 30), MaxWidth = 980 };
        var newCall = Ui.Button("New call", (_, _) => _ = NewCallAsync(), "PrimaryButton", "\uE717");
        var clear = Ui.Button("Clear history", (_, _) => _ = ClearAsync(), "GhostButton", "\uE74D");
        page.Children.Add(Ui.PageHeader("Calls", "Voice and video calls, and your call history.", clear, newCall));

        var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        foreach (var (key, label) in new[] { ("all", "All"), ("missed", "Missed"), ("video", "Video"), ("voice", "Voice") })
        {
            var rb = new RadioButton { Content = label, GroupName = "callFilter", IsChecked = key == "all", Margin = new Thickness(0, 0, 16, 0) };
            rb.Checked += (_, _) => { _filter = key; Fill(); };
            filters.Children.Add(rb);
        }
        page.Children.Add(filters);
        page.Children.Add(_body);
        _moreButton = Ui.Button("Show older calls", (_, _) => _ = LoadAsync(older: true));
        _moreButton.HorizontalAlignment = HorizontalAlignment.Center;
        _moreButton.Margin = new Thickness(0, 12, 0, 0);
        _moreButton.Visibility = Visibility.Collapsed;
        page.Children.Add(_moreButton);
        Content = Ui.Scroll(page);
    }

    protected override void Attach()
    {
        Listen(() => C.CallsChanged += Reload, () => C.CallsChanged -= Reload);
        Listen(() => C.CallUpdated += OnUpdated, () => C.CallUpdated -= OnUpdated);
        Reload();
        App.Settings.MissedCallsSeen = DateTime.UtcNow;
        App.Settings.Save();
        C.NewMissedCalls = 0;
        MainWindow.Instance?.UpdateBadges();
    }

    private void Reload() => _ = LoadAsync(older: false);
    private void OnUpdated(CallInfo call) => Reload();

    private async Task LoadAsync(bool older)
    {
        if (C.Api == null) { Fill(); return; }
        try
        {
            var page = await C.Api.CallLogAsync(older && _calls.Count > 0 ? _calls[^1].StartedAt : null, 50);
            if (!older) _calls.Clear();
            _calls.AddRange(page.Calls.Where(c => _calls.All(x => x.Id != c.Id)));
            _more = page.More;
            Fill();
        }
        catch (SyncApiException e) { Toaster.Show(e.Message); }
    }

    private void Fill()
    {
        _body.Children.Clear();
        _moreButton.Visibility = _more ? Visibility.Visible : Visibility.Collapsed;
        if (!C.IsSignedIn) return;

        var live = _calls.Where(c => c.Status == CallStatus.Active && !CallManager.IsInCall(c.ConversationId) && c.Participants.All(p => p.Username != C.Username)).ToList();
        if (live.Count > 0)
        {
            Section("Happening now");
            foreach (var c in live) _body.Children.Add(Row(c, true));
        }

        var shown = _calls.Where(c => c.Status is not (CallStatus.Ringing or CallStatus.Active)).Where(c => _filter switch
        {
            "missed" => IsMissed(c),
            "video" => c.Video,
            "voice" => !c.Video,
            _ => true,
        }).ToList();

        if (shown.Count == 0)
        {
            _body.Children.Add(Ui.Card(Ui.Empty("\uE717", _filter == "missed" ? "No missed calls" : "No calls yet",
                "Call anyone in your contacts by voice or video. Calls are end-to-end encrypted, and they're listed here so you can call back.",
                Ui.Button("New call", (_, _) => _ = NewCallAsync(), "PrimaryButton", "\uE717"))));
            return;
        }

        DateTime? day = null;
        foreach (var c in shown)
        {
            var d = c.StartedAt.ToLocalTime().Date;
            if (day != d) { Section(Ui.DayHeading(c.StartedAt)); day = d; }
            _body.Children.Add(Row(c, false));
        }
    }

    private static bool IsMissed(CallInfo c) => c.StartedBy != C.Username && c.Status is CallStatus.Missed or CallStatus.Canceled
        || c.StartedBy != C.Username && c.AnsweredAt == null && c.Status != CallStatus.Declined;

    private void Section(string text)
    {
        var s = Ui.Section(text);
        s.Margin = new Thickness(4, _body.Children.Count == 0 ? 0 : 18, 0, 8);
        _body.Children.Add(s);
    }

    private FrameworkElement Row(CallInfo call, bool live)
    {
        C.Conversations.TryGetValue(call.ConversationId, out var conv);
        bool outgoing = call.StartedBy == C.Username;
        bool missed = !live && IsMissed(call);
        string title = conv != null ? C.TitleOf(conv) : C.DisplayName(call.StartedBy);

        var dock = new DockPanel();
        var other = conv != null ? C.OtherPerson(conv) : null;
        FrameworkElement av = other != null ? Ui.Avatar(other.Username, other.DisplayName, 40, other.Presence)
            : conv != null ? ChatsView.GroupAvatar(conv, 40) : Ui.Avatar(call.StartedBy, title, 40);
        av.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(av, Dock.Left);
        dock.Children.Add(av);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (live)
            actions.Children.Add(Ui.Button("Join", (_, _) => _ = Ui.Try(() => CallManager.JoinAsync(call.Id, call.Video)), "PrimaryButton", call.Video ? "\uE714" : "\uE717"));
        else if (conv != null)
        {
            var time = Ui.Muted(Ui.Time(call.StartedAt), 12.5);
            time.VerticalAlignment = VerticalAlignment.Center;
            time.Margin = new Thickness(0, 0, 12, 0);
            actions.Children.Add(time);
            actions.Children.Add(Ui.IconButton("\uE717", "Voice call", (_, _) => _ = Ui.Try(() => CallManager.StartAsync(conv, false))));
            actions.Children.Add(Ui.IconButton("\uE714", "Video call", (_, _) => _ = Ui.Try(() => CallManager.StartAsync(conv, true))));
            actions.Children.Add(Ui.IconButton("\uE8BD", "Message", (_, _) => MainWindow.Instance?.OpenChat(conv.Id)));
        }
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var t = Ui.Text(title, 14, FontWeights.SemiBold);
        if (missed) t.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Busy");
        names.Children.Add(t);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        string glyph = missed ? "\uE778" : outgoing ? "\uE898" : "\uE896";
        line.Children.Add(Ui.Icon(glyph, 11, missed ? "Brush.Busy" : "Brush.TextMuted"));
        string kind = call.Video ? "Video call" : "Voice call";
        string detail = live ? $"{call.Participants.Count} in the call now"
            : missed ? "Missed"
            : call.Status == CallStatus.Declined ? (outgoing ? "Declined" : "You declined")
            : call.AnsweredAt is DateTime a && call.EndedAt is DateTime e ? Ui.Duration(e - a)
            : outgoing ? "No answer" : "Canceled";
        var lt = Ui.Muted($"  {(outgoing ? "Outgoing" : "Incoming")} {kind.ToLowerInvariant()} · {detail}", 12.5);
        line.Children.Add(lt);
        names.Children.Add(line);
        dock.Children.Add(names);

        var card = Ui.Card(dock, 14);
        card.Margin = new Thickness(0, 0, 0, 8);
        return card;
    }

    private static async Task NewCallAsync()
    {
        var people = PeoplePicker.Pick("Start a call", "Pick one person for a call, or several for a group call.", "Next");
        if (people == null || people.Count == 0) return;
        int pick = Dialog.Choose("Video or voice?", people.Count == 1 ? $"How do you want to call {people[0].DisplayName}?" : $"Start a group call with {people.Count} people.", "Voice call", "Video call");
        if (pick < 0) return;
        await Ui.Try(async () =>
        {
            var conv = people.Count == 1 ? await C.DirectChatAsync(people[0]) : await C.GroupAsync(people, null);
            await CallManager.StartAsync(conv, pick == 1);
        });
    }

    private async Task ClearAsync()
    {
        if (!Dialog.Ask("Clear call history?", "Your list of past calls is cleared on all your devices. It doesn't affect anyone else's history.", "Clear", danger: true)) return;
        if (await Ui.Try(() => C.Api!.ClearCallLogAsync(), "Call history cleared.")) Reload();
    }
}
