using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using RingHawk.Core;
using RingHawk.Views;

namespace RingHawk.Services;

/// <summary>
/// Calls: starting them, ringing for incoming ones, and connecting the call window to the server
/// (who joined and left, the WebRTC connection messages, chat during the call, voicemail when no one answers).
/// </summary>
public static class CallManager
{
    private static readonly Dictionary<string, CallSession> Sessions = [];
    private static readonly Dictionary<string, IncomingCallWindow> Ringing = [];
    private static RingClient C => RingClient.Current;

    public static void Start()
    {
        C.CallRinging += OnRinging;
        C.CallUpdated += OnUpdated;
        C.Signal += (callId, from, fromUser, data) => { if (Sessions.TryGetValue(callId, out var s)) s.OnSignal(from, fromUser, data); };
        C.MessageArrived += m => { foreach (var s in Sessions.Values.Where(s => s.Conv.Id == m.ConversationId)) _ = s.OnMessageAsync(m); };
        C.SignedInChanged += () => { if (!C.IsSignedIn) HangUpAll(); };
    }

    public static bool InAnyCall => Sessions.Count > 0;
    /// <summary>How many times a call page has loaded and said it's ready (checked by the self-test).</summary>
    public static int PagesReady { get; internal set; }
    public static bool IsInCall(string conversationId) => Sessions.Values.Any(s => s.Conv.Id == conversationId);

    /// <summary>Calls a conversation (one person or a group). For a meeting, pass its id: meetings don't ring.</summary>
    public static async Task StartAsync(ConversationSummary conv, bool video, string? meetingId = null)
    {
        if (C.Api == null) return;
        if (Sessions.Values.FirstOrDefault(s => s.Conv.Id == conv.Id) is { } existing) { existing.Window.Activate(); return; }
        if (InAnyCall && !Dialog.Ask("End your current call?", "You're already in a call. End it and start this one?", "End and call")) return;
        HangUpAll();
        var joined = await C.Api.StartCallAsync(new StartCallRequest(conv.Id, video, meetingId));
        Open(conv, joined, outgoing: joined.Call.Status == CallStatus.Ringing && joined.Call.StartedBy == C.Username, cameraOff: !video);
    }

    /// <summary>Joins a call that's already going (answering it, or joining a meeting in progress).</summary>
    public static async Task JoinAsync(string callId, bool video)
    {
        if (C.Api == null) return;
        if (Sessions.TryGetValue(callId, out var existing)) { existing.Window.Activate(); return; }
        HangUpAll();
        var joined = await C.Api.JoinCallAsync(callId);
        var conv = C.Conversations.TryGetValue(joined.Call.ConversationId, out var c) ? c : await C.RefreshConversationAsync(joined.Call.ConversationId);
        if (conv == null) { Toaster.Show("That call isn't in one of your chats anymore."); return; }
        Open(conv, joined, outgoing: false, cameraOff: !video);
    }

    private static void Open(ConversationSummary conv, JoinCallResponse joined, bool outgoing, bool cameraOff)
    {
        var s = new CallSession(conv, joined, outgoing, cameraOff);
        Sessions[joined.Call.Id] = s;
        s.Closed += () => Sessions.Remove(joined.Call.Id);
        s.Begin();
    }

    public static void HangUpAll()
    {
        foreach (var s in Sessions.Values.ToList()) s.HangUp(playSound: false);
        foreach (var w in Ringing.Values.ToList()) w.Close();
        Ringing.Clear();
        Sounds.Stop(Sounds.Ringtone);
        Sounds.Stop(Sounds.Outgoing);
    }

    // ----- Incoming calls -----

    private static async void OnRinging(CallInfo call)
    {
        if (call.StartedBy == C.Username || Sessions.ContainsKey(call.Id) || Ringing.ContainsKey(call.Id)) return;
        // Do Not Disturb: don't ring. The call times out as missed and the caller can leave voicemail.
        if (App.Settings.DoNotDisturb || SelfTest.IsRunning) return;
        var conv = C.Conversations.TryGetValue(call.ConversationId, out var c) ? c : await C.RefreshConversationAsync(call.ConversationId);
        if (conv == null) return;
        var w = new IncomingCallWindow(conv, call, silent: C.Profile?.Status == Presence.Busy || !App.Settings.CallSounds);
        Ringing[call.Id] = w;
        w.Closed += (_, _) =>
        {
            Ringing.Remove(call.Id);
            if (Ringing.Count == 0) Sounds.Stop(Sounds.Ringtone);
        };
        w.Answer += async video =>
        {
            w.Close();
            await Ui.Try(() => JoinAsync(call.Id, video));
        };
        w.Decline += async () =>
        {
            w.Close();
            await Ui.Try(() => C.Api!.DeclineCallAsync(call.Id));
        };
        w.Show();
        Notifier.Flash(w);
        string who = C.DisplayName(call.StartedBy);
        Notifier.Notify(conv.Kind == ConversationKind.Direct ? $"{who} is calling" : $"{who} is calling {C.TitleOf(conv)}",
            call.Video ? "Video call" : "Voice call", () => w.Activate(), sound: false);
    }

    private static void OnUpdated(CallInfo call)
    {
        if (Ringing.TryGetValue(call.Id, out var w))
        {
            // Stop ringing when it ended, or when I answered on another device
            bool over = call.Status is not (CallStatus.Ringing or CallStatus.Active);
            bool answeredElsewhere = call.Participants.Any(p => p.Username == C.Username);
            if (over || answeredElsewhere) w.Close();
        }
        if (Sessions.TryGetValue(call.Id, out var s)) s.OnUpdated(call);
    }
}

/// <summary>One call in its window.</summary>
public sealed class CallSession
{
    public ConversationSummary Conv { get; private set; }
    public CallWindow Window { get; }
    public event Action? Closed;

    private CallInfo _call;
    private readonly string _me;
    private readonly List<IceServer> _ice;
    private readonly bool _outgoing;
    private readonly bool _cameraOff;
    private readonly HashSet<string> _peers = [];
    private string? _vmReason;
    private bool _someoneAnswered, _left, _voicemailMode, _closed, _windowClosing;
    private static RingClient C => RingClient.Current;

    public CallSession(ConversationSummary conv, JoinCallResponse joined, bool outgoing, bool cameraOff)
    {
        Conv = conv;
        _call = joined.Call;
        _me = joined.MySessionId;
        _ice = joined.IceServers;
        _outgoing = outgoing;
        _cameraOff = cameraOff;
        _someoneAnswered = !outgoing;
        Window = new CallWindow(Title());
        Window.PageMessage += OnPage;
        Window.Closing += (_, _) => { _windowClosing = true; if (!_closed) HangUp(); };
        Window.Closed += (_, _) => Finish();
    }

    private string Title() => (_call.Video ? "Video call: " : "Call: ") + C.TitleOf(Conv);

    public void Begin()
    {
        Window.Show();
        Window.Activate();
        if (_outgoing && App.Settings.CallSounds) Sounds.Play(Sounds.Outgoing, loop: true, volume: 0.5);
    }

    private object Person(string sessionId, string username) => new { sessionId, username, displayName = C.DisplayName(username) };

    private JsonObject Prefs() => new()
    {
        ["camera"] = App.Settings.Camera, ["mic"] = App.Settings.Microphone, ["speaker"] = App.Settings.Speaker,
        ["noiseSuppression"] = App.Settings.NoiseSuppression,
    };

    private void Init()
    {
        if (_voicemailMode)
        {
            var other = C.OtherPerson(Conv);
            Window.Post(new
            {
                type = "init", mode = "voicemail", title = $"Leave a message for {C.TitleOf(Conv)}",
                me = Person(_me, C.Username), callee = other == null ? null : Person("", other.Username), video = _call.Video, prefs = Prefs(), reason = _vmReason,
            });
            return;
        }
        var peers = _call.Participants.Where(p => p.SessionId != _me).Select(p => Person(p.SessionId, p.Username)).ToList();
        foreach (var p in _call.Participants) if (p.SessionId != _me) _peers.Add(p.SessionId);
        Window.Post(new
        {
            type = "init", mode = "call", title = C.TitleOf(Conv),
            me = Person(_me, C.Username),
            call = new { id = _call.Id, video = _call.Video, group = Conv.Kind != ConversationKind.Direct },
            ice = _ice.Select(i => new { urls = i.Urls, username = i.Username, credential = i.Credential }),
            prefs = Prefs(), peers, startMuted = App.Settings.StartMuted, startCameraOff = _cameraOff || App.Settings.StartCameraOff,
        });
        if (_outgoing && !_someoneAnswered) Window.Post(new { type = "status", text = Conv.Kind == ConversationKind.Direct ? "Ringing…" : "Ringing everyone…" });
    }

    // ----- From the server -----

    public void OnSignal(string from, string fromUser, JsonNode data) =>
        Window.Post(new JsonObject { ["type"] = "signal", ["from"] = from, ["fromUser"] = fromUser, ["data"] = data.DeepClone() });

    public void OnUpdated(CallInfo call)
    {
        _call = call;
        bool going = call.Status is CallStatus.Ringing or CallStatus.Active;
        // Once a call is over the server lists everyone who took part, without devices
        var now = going
            ? call.Participants.Where(p => p.SessionId.Length > 0 && p.SessionId != _me).GroupBy(p => p.SessionId).ToDictionary(g => g.Key, g => g.First())
            : [];
        foreach (var gone in _peers.Where(x => !now.ContainsKey(x)).ToList())
        {
            _peers.Remove(gone);
            Window.Post(new { type = "peer-left", sessionId = gone });
        }
        foreach (var (sid, p) in now)
        {
            if (!_peers.Add(sid)) continue;
            Window.Post(new { type = "peer-joined", peer = Person(sid, p.Username) });
            if (!_someoneAnswered)
            {
                _someoneAnswered = true;
                Sounds.Stop(Sounds.Outgoing);
                Window.Post(new { type = "status", text = (string?)null });
            }
        }

        if (call.Status is CallStatus.Ringing or CallStatus.Active || _voicemailMode || _left) return;
        Sounds.Stop(Sounds.Outgoing);
        // No one picked up a one-on-one call: offer to leave a voice or video message
        if (_outgoing && !_someoneAnswered && Conv.Kind == ConversationKind.Direct && call.Status is CallStatus.Missed or CallStatus.Declined)
        {
            string who = C.DisplayName(C.OtherPerson(Conv)?.Username ?? "", "They");
            _vmReason = call.Status == CallStatus.Declined ? $"{RingClient.FirstName(who)} can't talk right now. Leave a message they can play later." : $"{RingClient.FirstName(who)} didn't answer. Leave a message they can play later.";
            _voicemailMode = true;
            Window.Reload();
            return;
        }
        End(call.Status == CallStatus.Declined ? "Call declined" : _someoneAnswered ? "Call ended" : "No answer");
    }

    public async Task OnMessageAsync(MessageEnvelope m)
    {
        if (_voicemailMode || C.Keys == null) return;
        try
        {
            if (await C.Keys.OpenAsync(Conv, m) is { Type: BodyType.Text, Text: { } text })
                Window.Post(new { type = "chat", from = m.Sender, displayName = C.DisplayName(m.Sender), text, mine = m.Sender == C.Username, at = m.SentAt });
        }
        catch (Exception e) when (e is SyncApiException or System.Security.Cryptography.CryptographicException) { /* skip */ }
    }

    // ----- From the page -----

    private async void OnPage(string type, JsonObject msg)
    {
        try
        {
            switch (type)
            {
                case "ready":
                    CallManager.PagesReady++;
                    Init();
                    break;
                case "signal":
                    if (C.Live != null && msg["to"]?.GetValue<string>() is string to && msg["data"] is JsonNode data)
                        await C.Live.SendSignalAsync(_call.Id, to, data.DeepClone());
                    break;
                case "connected":
                    Sounds.Stop(Sounds.Outgoing);
                    break;
                case "hangup":
                    HangUp();
                    break;
                case "chat-send":
                    if (msg["text"]?.GetValue<string>() is { Length: > 0 } text && C.Keys != null)
                        await C.Keys.SendTextAsync(Conv, text);
                    break;
                case "add-people":
                    await AddPeopleAsync();
                    break;
                case "voicemail":
                    await SendVoicemailAsync(msg);
                    break;
                case "voicemail-cancel":
                    Close();
                    break;
                case "device-choice":
                    App.Settings.Camera = msg["camera"]?.GetValue<string>();
                    App.Settings.Microphone = msg["mic"]?.GetValue<string>();
                    App.Settings.Speaker = msg["speaker"]?.GetValue<string>();
                    if (msg["noiseSuppression"] is JsonValue ns && ns.TryGetValue(out bool b)) App.Settings.NoiseSuppression = b;
                    App.Settings.Save();
                    break;
                case "error":
                    string what = msg["message"]?.GetValue<string>() ?? "";
                    Window.Post(new { type = "banner", text = what.StartsWith("camera") ? "Your camera isn't available. Others can still hear you."
                        : what.StartsWith("microphone") ? "Your microphone isn't available. Check it in Windows Settings > Privacy > Microphone." : what, ms = 7000 });
                    break;
            }
        }
        catch (SyncApiException e) { Window.Post(new { type = "banner", text = e.Message, ms = 6000 }); }
    }

    private async Task AddPeopleAsync()
    {
        if (Conv.Kind == ConversationKind.Direct)
        {
            Window.Post(new { type = "banner", text = "To call more people, make a group in Chats and call the group.", ms = 6000 });
            return;
        }
        var people = PeoplePicker.Pick("Add people to the call", "They'll be added to the group and their RingHawk will ring.", "Add and ring",
            Conv.Members.Select(m => m.Username));
        if (people == null || people.Count == 0) return;
        Conv = await C.Keys!.ChangeMembersAsync(Conv, people, null);
        C.Conversations[Conv.Id] = Conv;
        await C.Api!.RingAsync(_call.Id);
        Window.Post(new { type = "banner", text = $"Ringing {string.Join(", ", people.Select(p => RingClient.FirstName(p.DisplayName)))}…", ms = 4000 });
    }

    private async Task SendVoicemailAsync(JsonObject msg)
    {
        byte[] bytes = Convert.FromBase64String(msg["data"]!.GetValue<string>());
        string mime = msg["mime"]?.GetValue<string>() ?? "audio/webm";
        int seconds = msg["seconds"]?.GetValue<int>() ?? 0;
        bool video = msg["video"]?.GetValue<bool>() ?? false;
        if (bytes.Length > Protocol.MaxBlobBytes) { Window.Post(new { type = "banner", text = "That message is too long to send. Try a shorter one.", ms = 6000 }); return; }
        string name = $"{(video ? "Video" : "Voice")} message {DateTime.Now:yyyy-MM-dd h.mm tt}.webm";
        await C.Keys!.SendFileAsync(Conv, name, mime, bytes, BodyType.Voicemail, MessageKind.Voicemail, seconds, video);
        Window.Post(new { type = "voicemail-sent" });
        Toaster.Show("Message sent.");
        await Task.Delay(1200);
        Close();
    }

    // ----- Ending -----

    public void HangUp(bool playSound = true)
    {
        if (!_left && !_voicemailMode && C.Api != null)
        {
            _left = true;
            var api = C.Api;
            _ = Task.Run(async () => { try { await api.LeaveCallAsync(_call.Id); } catch { /* the server notices when we drop */ } });
        }
        _left = true;
        if (playSound && App.Settings.CallSounds && !_voicemailMode) Sounds.Play(Sounds.EndCall, volume: 0.6);
        Close();
    }

    private void End(string why)
    {
        _left = true;
        if (App.Settings.CallSounds) Sounds.Play(Sounds.EndCall, volume: 0.6);
        Window.Post(new { type = "end", reason = why });
        Window.Post(new { type = "status", text = why });
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        t.Tick += (_, _) => { t.Stop(); Close(); };
        t.Start();
    }

    private void Close()
    {
        if (_closed) return;
        _closed = true;
        Sounds.Stop(Sounds.Outgoing);
        try { Window.Post(new { type = "end" }); } catch { /* ignore */ }
        if (!_windowClosing) Window.Close();
        Finish();
    }

    private bool _finished;
    private void Finish()
    {
        if (_finished) return;
        _finished = true;
        _closed = true;
        Sounds.Stop(Sounds.Outgoing);
        Closed?.Invoke();
        _ = MainWindow.Instance?.RefreshMissedCountAsync();
    }
}
