using System.Windows;
using System.Windows.Controls;
using RingHawk.Core;
using RingHawk.Services;

namespace RingHawk.Views;

/// <summary>Meetings: group video calls planned ahead (or right now) that people join when it's time.</summary>
public sealed class MeetingsView : RingPage
{
    private static RingClient C => RingClient.Current;
    private readonly StackPanel _body = new();

    public MeetingsView()
    {
        var page = new StackPanel { Margin = new Thickness(32, 26, 32, 30), MaxWidth = 980 };
        page.Children.Add(Ui.PageHeader("Meetings", "Group video calls you can plan ahead.",
            Ui.Button("Join with a code", (_, _) => _ = JoinByCodeAsync(), "GhostButton", "\uE8AD"),
            Ui.Button("Schedule", (_, _) => _ = ScheduleAsync(now: false), "GhostButton", "\uE787"),
            Ui.Button("Meet now", (_, _) => _ = ScheduleAsync(now: true), "PrimaryButton", "\uE714")));
        page.Children.Add(_body);
        Content = Ui.Scroll(page);
    }

    protected override void Attach()
    {
        Listen(() => C.MeetingChanged += OnMeeting, () => C.MeetingChanged -= OnMeeting);
        Listen(() => C.CallUpdated += OnCall, () => C.CallUpdated -= OnCall);
        Listen(() => C.ConversationsChanged += Reload, () => C.ConversationsChanged -= Reload);
        Reload();
    }

    private void OnMeeting(MeetingInfo _) => Reload();
    private void OnCall(CallInfo c) { if (c.MeetingId != null) Reload(); }
    private void Reload() => _ = LoadAsync();

    private async Task LoadAsync()
    {
        if (C.Api == null) return;
        List<MeetingInfo> meetings;
        try { meetings = (await C.Api.MeetingsAsync()).Meetings; }
        catch (SyncApiException e) { Toaster.Show(e.Message); return; }
        MeetingReminders.Update(meetings);
        _body.Children.Clear();

        var now = DateTime.UtcNow;
        var live = meetings.Where(m => !m.Canceled && m.ActiveCallId != null).ToList();
        var upcoming = meetings.Where(m => !m.Canceled && m.ActiveCallId == null && m.StartsAt.AddMinutes(m.DurationMinutes) > now).OrderBy(m => m.StartsAt).ToList();
        var past = meetings.Where(m => !m.Canceled && m.ActiveCallId == null && m.StartsAt.AddMinutes(m.DurationMinutes) <= now).OrderByDescending(m => m.StartsAt).Take(10).ToList();

        if (live.Count > 0) { Section("Happening now"); foreach (var m in live) _body.Children.Add(Row(m, live: true)); }
        Section("Upcoming");
        if (upcoming.Count == 0)
            _body.Children.Add(Ui.Card(Ui.Empty("\uE787", "No meetings planned",
                "Schedule a group video call for later, and everyone you invite sees it here with a reminder before it starts. Or meet right now.",
                Ui.Button("Schedule a meeting", (_, _) => _ = ScheduleAsync(false), "PrimaryButton", "\uE787"))));
        foreach (var m in upcoming) _body.Children.Add(Row(m, live: false));
        if (past.Count > 0) { Section("Earlier"); foreach (var m in past) _body.Children.Add(Row(m, live: false, past: true)); }
    }

    private void Section(string text)
    {
        var s = Ui.Section(text);
        s.Margin = new Thickness(4, _body.Children.Count == 0 ? 0 : 20, 0, 8);
        _body.Children.Add(s);
    }

    private FrameworkElement Row(MeetingInfo m, bool live, bool past = false)
    {
        C.Conversations.TryGetValue(m.ConversationId, out var conv);
        string title = conv != null ? C.TitleOf(conv) : "Meeting";
        var dock = new DockPanel();

        var date = new Border { Width = 56, Margin = new Thickness(0, 0, 16, 0), CornerRadius = new CornerRadius(10), Padding = new Thickness(0, 6, 0, 6) };
        date.SetResourceReference(Border.BackgroundProperty, live ? "Brush.LiveBg" : "Brush.AccentSoft");
        var ds = new StackPanel();
        var mon = Ui.Text(m.StartsAt.ToLocalTime().ToString("MMM").ToUpperInvariant(), 11, FontWeights.Bold, live ? "Brush.LiveText" : "Brush.AccentInk");
        mon.HorizontalAlignment = HorizontalAlignment.Center;
        var day = Ui.Text(m.StartsAt.ToLocalTime().Day.ToString(), 20, FontWeights.Bold, live ? "Brush.LiveText" : "Brush.AccentInk");
        day.HorizontalAlignment = HorizontalAlignment.Center;
        ds.Children.Add(mon);
        ds.Children.Add(day);
        date.Child = ds;
        DockPanel.SetDock(date, Dock.Left);
        dock.Children.Add(date);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!past)
        {
            bool soon = m.StartsAt - DateTime.UtcNow < TimeSpan.FromMinutes(15);
            actions.Children.Add(Ui.Button(live ? "Join now" : soon ? "Start" : "Join", (_, _) => _ = JoinAsync(m), live || soon ? "PrimaryButton" : "GhostButton", "\uE714"));
        }
        var more = Ui.IconButton("\uE712", "More", (s, ev) =>
        {
            var items = new List<(string, Action?)>
            {
                ("Copy meeting code", () => { try { Clipboard.SetText(m.Code); Toaster.Show($"Copied {m.Code}."); } catch { /* clipboard busy */ } }),
            };
            if (conv != null) items.Add(("Open meeting chat", () => MainWindow.Instance?.OpenChat(conv.Id)));
            if (m.Host == C.Username && !past)
            {
                items.Add(("Change time…", () => _ = RescheduleAsync(m)));
                items.Add(("-", null));
                items.Add(("Cancel meeting…", () => _ = CancelAsync(m)));
            }
            Ui.ShowMenu((FrameworkElement)s, Ui.Menu([.. items]));
        });
        more.Margin = new Thickness(6, 0, 0, 0);
        actions.Children.Add(more);
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(Ui.Text(title, 14.5, FontWeights.SemiBold));
        var start = m.StartsAt.ToLocalTime();
        string when = $"{start:dddd} {start:h:mm tt} – {start.AddMinutes(m.DurationMinutes):h:mm tt}";
        int people = conv?.Members.Count ?? 0;
        names.Children.Add(Ui.Muted($"{when} · {people} {(people == 1 ? "person" : "people")} · Hosted by {(m.Host == C.Username ? "you" : C.DisplayName(m.Host))} · Code {m.Code}", 12.5));
        if (live) { var p = Ui.Pill("Live now", "Brush.LiveBg", "Brush.LiveText"); p.HorizontalAlignment = HorizontalAlignment.Left; p.Margin = new Thickness(0, 6, 0, 0); names.Children.Add(p); }
        dock.Children.Add(names);

        var card = Ui.Card(dock, 14);
        card.Margin = new Thickness(0, 0, 0, 8);
        if (past) card.Opacity = 0.7;
        return card;
    }

    public static async Task JoinAsync(MeetingInfo m)
    {
        await Ui.Try(async () =>
        {
            var conv = C.Conversations.TryGetValue(m.ConversationId, out var c) ? c : await C.RefreshConversationAsync(m.ConversationId);
            if (conv == null) { Toaster.Show("You're not in this meeting anymore."); return; }
            if (m.ActiveCallId != null) await CallManager.JoinAsync(m.ActiveCallId, true);
            else await CallManager.StartAsync(conv, true, m.Id);
        });
    }

    private async Task ScheduleAsync(bool now)
    {
        var people = PeoplePicker.Pick(now ? "Meet now" : "Schedule a meeting", "Who's invited? They'll see the meeting and can join when it starts.", "Next");
        if (people == null || people.Count == 0) return;

        var title = Dialog.Input(now ? "Quick meeting" : "", 80, "Like Sunday family call");
        var date = new DatePicker { SelectedDate = DateTime.Today, DisplayDateStart = DateTime.Today };
        var time = new ComboBox();
        var startOptions = new List<DateTime>();
        var first = DateTime.Now.AddMinutes(15 - DateTime.Now.Minute % 15).AddSeconds(-DateTime.Now.Second);
        for (int i = 0; i < 96; i++) startOptions.Add(DateTime.Today.AddMinutes(i * 15));
        foreach (var t in startOptions) time.Items.Add(t.ToString("h:mm tt"));
        time.SelectedIndex = Math.Min(95, (int)(first - DateTime.Today).TotalMinutes / 15 % 96);
        var duration = new ComboBox();
        int[] lengths = [15, 30, 45, 60, 90, 120, 180];
        foreach (int l in lengths) duration.Items.Add(l < 60 ? $"{l} minutes" : l == 60 ? "1 hour" : $"{l / 60.0:0.#} hours");
        duration.SelectedIndex = 3;

        var form = new StackPanel();
        form.Children.Add(Dialog.Field("Name", title));
        if (!now)
        {
            form.Children.Add(Dialog.Field("Day", date));
            form.Children.Add(Dialog.Field("Starts at", time));
        }
        form.Children.Add(Dialog.Field("How long", duration));
        form.Children.Add(Ui.Muted($"Invited: {string.Join(", ", people.Select(p => p.DisplayName))}", 12.5, wrap: true));
        var d = new Dialog(now ? "Meet now" : "Schedule a meeting", 460) { Body = form };
        d.AddButton("Cancel", result: false);
        d.AddButton(now ? "Start meeting" : "Schedule", isDefault: true, result: true);
        if (d.ShowDialog() != true) return;

        DateTime startsLocal = now ? DateTime.Now : (date.SelectedDate ?? DateTime.Today).Date + startOptions[Math.Max(0, time.SelectedIndex)].TimeOfDay;
        if (!now && startsLocal < DateTime.Now.AddMinutes(-5)) { Toaster.Show("Pick a time that hasn't passed yet."); return; }
        string name = title.Text.Trim().Length > 0 ? title.Text.Trim() : "Meeting";
        int minutes = lengths[Math.Max(0, duration.SelectedIndex)];

        await Ui.Try(async () =>
        {
            var conv = await C.GroupAsync(people, name, ConversationKind.Meeting);
            var meeting = await C.Api!.CreateMeetingAsync(new CreateMeetingRequest(conv.Id, startsLocal.ToUniversalTime(), minutes));
            Reload();
            if (now) await JoinAsync(meeting);
            else Toaster.Show($"Scheduled {name} for {startsLocal:dddd h:mm tt}.");
        });
    }

    private async Task RescheduleAsync(MeetingInfo m)
    {
        var start = m.StartsAt.ToLocalTime();
        var date = new DatePicker { SelectedDate = start.Date, DisplayDateStart = DateTime.Today };
        var time = new ComboBox();
        for (int i = 0; i < 96; i++) time.Items.Add(DateTime.Today.AddMinutes(i * 15).ToString("h:mm tt"));
        time.SelectedIndex = (int)start.TimeOfDay.TotalMinutes / 15;
        var form = new StackPanel();
        form.Children.Add(Dialog.Field("Day", date));
        form.Children.Add(Dialog.Field("Starts at", time));
        var d = new Dialog("Change the time", 420) { Body = form };
        d.AddButton("Cancel", result: false);
        d.AddButton("Save", isDefault: true, result: true);
        if (d.ShowDialog() != true) return;
        var when = (date.SelectedDate ?? start.Date).Date.AddMinutes(Math.Max(0, time.SelectedIndex) * 15);
        if (await Ui.Try(() => C.Api!.UpdateMeetingAsync(m.Id, new UpdateMeetingRequest(when.ToUniversalTime(), null, null)), "Meeting moved.")) Reload();
    }

    private async Task CancelAsync(MeetingInfo m)
    {
        if (!Dialog.Ask("Cancel this meeting?", "Everyone invited will see that it's canceled.", "Cancel meeting", danger: true)) return;
        if (await Ui.Try(() => C.Api!.UpdateMeetingAsync(m.Id, new UpdateMeetingRequest(null, null, true)), "Meeting canceled.")) Reload();
    }

    private static async Task JoinByCodeAsync()
    {
        var code = Dialog.Prompt("Join with a code", "Type the meeting code from your invite (like 7KQ-2MX). Codes work for people invited to the meeting.", "", "Join", 20);
        if (string.IsNullOrWhiteSpace(code) || C.Api == null) return;
        try { await JoinAsync(await C.Api.MeetingByCodeAsync(code)); }
        catch (SyncApiException) { Dialog.Show("Meeting not found", "There's no meeting with that code that you're invited to. Check the code, or ask the host to add you."); }
    }
}

/// <summary>Reminds you 5 minutes before a meeting and when it starts.</summary>
public static class MeetingReminders
{
    private static readonly Dictionary<string, MeetingInfo> Upcoming = [];
    private static readonly HashSet<string> Reminded = [];
    private static System.Windows.Threading.DispatcherTimer? _timer;

    public static void Start()
    {
        if (_timer != null) return;
        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _timer.Tick += (_, _) => Check();
        _timer.Start();
        RingClient.Current.SignedInChanged += async () =>
        {
            Upcoming.Clear();
            if (RingClient.Current.Api == null) return;
            try { Update((await RingClient.Current.Api.MeetingsAsync()).Meetings); } catch (SyncApiException) { /* next time */ }
        };
        RingClient.Current.MeetingChanged += m => Update([m], merge: true);
    }

    public static void Update(List<MeetingInfo> meetings, bool merge = false)
    {
        if (!merge) Upcoming.Clear();
        foreach (var m in meetings)
        {
            if (m.Canceled || m.StartsAt < DateTime.UtcNow.AddMinutes(-1)) Upcoming.Remove(m.Id);
            else Upcoming[m.Id] = m;
        }
    }

    private static void Check()
    {
        var c = RingClient.Current;
        if (!c.IsSignedIn) return;
        foreach (var m in Upcoming.Values.ToList())
        {
            var left = m.StartsAt - DateTime.UtcNow;
            string key5 = m.Id + ":5", key0 = m.Id + ":0";
            string title = c.Conversations.TryGetValue(m.ConversationId, out var conv) ? c.TitleOf(conv) : "Your meeting";
            if (left <= TimeSpan.FromMinutes(5) && left > TimeSpan.FromMinutes(1) && Reminded.Add(key5))
                Notifier.Notify("Meeting in 5 minutes", $"{title} starts at {m.StartsAt.ToLocalTime():h:mm tt}.", () => MainWindow.Instance?.GoTo("meetings"));
            if (left <= TimeSpan.Zero && Reminded.Add(key0))
            {
                Notifier.Notify("Meeting starting", $"{title} is starting now. Click to join.", () => _ = MeetingsView.JoinAsync(m));
                Upcoming.Remove(m.Id);
            }
        }
    }
}
