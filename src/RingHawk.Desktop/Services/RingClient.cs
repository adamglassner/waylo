using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using RingHawk.Core;

namespace RingHawk.Services;

/// <summary>What's kept on this PC to stay signed in. The data key is locked with Windows (DPAPI, this Windows account only).</summary>
public sealed class SavedSession
{
    public string Server { get; set; } = "";
    public string Username { get; set; } = "";
    public string Token { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string IdentityPublic { get; set; } = "";
    public string IdentitySealed { get; set; } = "";
    public string ProtectedDataKey { get; set; } = "";

    private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RingHawk", "account.json");

    public static SavedSession? Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<SavedSession>(File.ReadAllText(FilePath)) : null; }
        catch { return null; }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void Delete()
    {
        try { File.Delete(FilePath); } catch { /* ignore */ }
    }

    public static string Protect(byte[] data) =>
        Convert.ToBase64String(ProtectedData.Protect(data, "RingHawk data key"u8.ToArray(), DataProtectionScope.CurrentUser));

    public static byte[] Unprotect(string text) =>
        ProtectedData.Unprotect(Convert.FromBase64String(text), "RingHawk data key"u8.ToArray(), DataProtectionScope.CurrentUser);
}

/// <summary>
/// The signed-in account and everything live about it: contacts, chats, presence, calls and the live connection.
/// Every page reads from here and listens to its events (always raised on the UI thread).
/// </summary>
public sealed class RingClient
{
    public static RingClient Current { get; } = new();

    public SyncApiClient? Api { get; private set; }
    public SignedIn? Me { get; private set; }
    public KeyRing? Keys { get; private set; }
    public LiveClient? Live { get; private set; }
    public ProfileResponse? Profile { get; private set; }
    public ServerInfo? Server { get; private set; }
    public string ServerAddress { get; private set; } = "";
    public bool IsSignedIn => Me != null;
    public bool IsConnected { get; private set; }
    public string SessionId => Me?.Session.SessionId ?? "";
    public string Username => Me?.Session.Username ?? "";

    public List<ContactEntry> Contacts { get; private set; } = [];
    public Dictionary<string, ConversationSummary> Conversations { get; } = [];
    private readonly Dictionary<string, string> _titles = [];
    private readonly Dictionary<string, UserCard> _people = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]?> _avatars = new(StringComparer.OrdinalIgnoreCase);

    // ----- Events (UI thread) -----
    public event Action? SignedInChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action? ContactsChanged;
    public event Action? ConversationsChanged;
    public event Action<MessageEnvelope>? MessageArrived;
    public event Action<MessageEnvelope>? MessageEdited;
    public event Action<string, string>? MessageDeleted;
    public event Action<string, string>? Typing;
    public event Action<string, string, long>? ReadChanged;
    public event Action<UserCard>? PresenceChanged;
    public event Action? ProfileChanged;
    public event Action<CallInfo>? CallRinging;
    public event Action<CallInfo>? CallUpdated;
    public event Action<string, string, string, JsonNode>? Signal; // callId, fromSession, fromUser, data
    public event Action<MeetingInfo>? MeetingChanged;
    public event Action? VoicemailChanged;
    public event Action? CallsChanged;

    private static DeviceInfo Device => new(Environment.MachineName, "Windows", App.VersionText);

    private static void Ui(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) a();
        else d.InvokeAsync(a);
    }

    // ----- Signing in and out -----

    public async Task<ServerInfo> CheckServerAsync(string address)
    {
        using var api = new SyncApiClient(address);
        return await api.InfoAsync();
    }

    public async Task SignInAsync(string server, string username, string password)
    {
        var api = new SyncApiClient(server);
        var signed = await SyncAccount.LoginAsync(api, username, password, Device);
        await StartAsync(api, signed);
    }

    /// <summary>Creates an account. Returns the recovery key, to show once.</summary>
    public async Task<string> RegisterAsync(string server, string username, string displayName, string password, string? invite)
    {
        var api = new SyncApiClient(server);
        var (signed, recovery) = await SyncAccount.RegisterAsync(api, username, password, invite, Device, displayName: displayName);
        await StartAsync(api, signed);
        return recovery;
    }

    public async Task RecoverAsync(string server, string username, string recoveryKey, string newPassword)
    {
        var api = new SyncApiClient(server);
        var signed = await SyncAccount.RecoverAsync(api, username, recoveryKey, newPassword, Device);
        await StartAsync(api, signed);
    }

    /// <summary>Signs back in with the saved session (no password). False when there isn't one or it stopped working.</summary>
    public async Task<bool> ResumeAsync()
    {
        var saved = SavedSession.Load();
        if (saved == null || string.IsNullOrEmpty(saved.Token)) return false;
        try
        {
            var api = new SyncApiClient(saved.Server) { Token = saved.Token };
            byte[] dataKey = SavedSession.Unprotect(saved.ProtectedDataKey);
            var session = new SessionResponse(saved.Token, saved.Username, "", "", 0, 0, saved.DisplayName, saved.IdentityPublic, saved.IdentitySealed, saved.SessionId);
            await StartAsync(api, SignedIn.Open(session, dataKey), save: false);
            return true;
        }
        catch (SyncApiException e) when (e.IsAuthProblem)
        {
            await StopAsync();
            SavedSession.Delete();
            SignedInChanged?.Invoke();
            return false;
        }
        catch (SyncApiException)
        {
            return true; // offline: keep the saved session, the live connection keeps retrying
        }
        catch (CryptographicException)
        {
            SavedSession.Delete();
            return false;
        }
    }

    private async Task StartAsync(SyncApiClient api, SignedIn signed, bool save = true)
    {
        await StopAsync();
        Api = api;
        Me = signed;
        Keys = new KeyRing(signed, api);
        ServerAddress = api.BaseAddress.ToString().TrimEnd('/');
        if (save)
            new SavedSession
            {
                Server = ServerAddress, Username = signed.Session.Username, Token = signed.Session.Token, SessionId = signed.Session.SessionId ?? "",
                DisplayName = signed.Session.DisplayName ?? signed.Session.Username, IdentityPublic = signed.IdentityPublic,
                IdentitySealed = signed.Session.IdentitySealed ?? "", ProtectedDataKey = SavedSession.Protect(signed.DataKey),
            }.Save();

        Live = LiveClient.For(api);
        Live.Event += OnLive;
        Live.Connected += _ => Ui(async () =>
        {
            IsConnected = true;
            ConnectionChanged?.Invoke(true);
            await RefreshAllAsync(); // catch up on anything missed while offline
        });
        Live.Disconnected += _ => Ui(() => { if (IsConnected) { IsConnected = false; ConnectionChanged?.Invoke(false); } });
        Live.SignedOut += () => Ui(async () =>
        {
            await StopAsync();
            SavedSession.Delete();
            SignedInChanged?.Invoke();
            Toaster.Show("You were signed out of RingHawk. Sign in again to keep chatting.");
        });
        Live.Start();
        Ui(() => SignedInChanged?.Invoke());
        try { await RefreshAllAsync(); }
        catch (SyncApiException e) when (e.Error == "offline") { /* the live connection retries */ }
    }

    public async Task SignOutAsync()
    {
        try { if (Api != null) await Api.LogoutAsync(); } catch { /* signed out locally either way */ }
        await StopAsync();
        SavedSession.Delete();
        SignedInChanged?.Invoke();
    }

    private async Task StopAsync()
    {
        if (Live != null)
        {
            Live.Event -= OnLive;
            await Live.DisposeAsync();
        }
        Live = null;
        Api?.Dispose();
        Api = null; Me = null; Keys = null; Profile = null; Server = null;
        IsConnected = false;
        Contacts = [];
        Conversations.Clear();
        _titles.Clear();
        _people.Clear();
        _avatars.Clear();
    }

    // ----- Loading -----

    public async Task RefreshAllAsync()
    {
        if (Api == null) return;
        var info = Api.InfoAsync();
        var profile = Api.ProfileAsync();
        var contacts = Api.ContactsAsync();
        var convs = Api.ConversationsAsync();
        await Task.WhenAll(info, profile, contacts, convs);
        Server = info.Result;
        Profile = profile.Result;
        Contacts = contacts.Result;
        foreach (var c in Contacts) _people[c.User.Username] = c.User;
        Conversations.Clear();
        foreach (var c in convs.Result) Conversations[c.Id] = c;
        foreach (var c in convs.Result) await LoadTitleAsync(c);
        ProfileChanged?.Invoke();
        ContactsChanged?.Invoke();
        ConversationsChanged?.Invoke();
        VoicemailChanged?.Invoke();
        CallsChanged?.Invoke();
    }

    public async Task<ConversationSummary?> RefreshConversationAsync(string id)
    {
        if (Api == null) return null;
        try
        {
            var c = await Api.ConversationAsync(id);
            Conversations[id] = c;
            await LoadTitleAsync(c);
            return c;
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            Conversations.Remove(id);
            return null;
        }
    }

    public async Task RefreshContactsAsync()
    {
        if (Api == null) return;
        Contacts = await Api.ContactsAsync();
        foreach (var c in Contacts) _people[c.User.Username] = c.User;
        ContactsChanged?.Invoke();
    }

    public async Task RefreshProfileAsync()
    {
        if (Api == null) return;
        Profile = await Api.ProfileAsync();
        ProfileChanged?.Invoke();
    }

    private async Task LoadTitleAsync(ConversationSummary c)
    {
        if (Keys == null || c.SealedTitle == null) { _titles.Remove(c.Id); return; }
        if (await Keys.TitleAsync(c) is string t) _titles[c.Id] = t;
    }

    // ----- Names and pictures -----

    /// <summary>What a conversation is called: the other person (one-on-one), or the group's name, or its members' names.</summary>
    public string TitleOf(ConversationSummary c)
    {
        if (_titles.TryGetValue(c.Id, out var t)) return t;
        var others = c.Members.Where(m => m.Username != Username).ToList();
        if (others.Count == 0) return c.Kind == ConversationKind.Direct ? "Just you" : "Empty group";
        if (c.Kind == ConversationKind.Direct) return DisplayName(others[0].Username, others[0].DisplayName);
        var names = others.Select(m => FirstName(DisplayName(m.Username, m.DisplayName))).ToList();
        return names.Count <= 3 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(3))} and {names.Count - 3} more";
    }

    public UserCard? OtherPerson(ConversationSummary c)
    {
        if (c.Kind != ConversationKind.Direct) return null;
        var m = c.Members.FirstOrDefault(x => x.Username != Username);
        return m == null ? null : Person(m.Username) ?? new UserCard(m.Username, m.DisplayName, m.IdentityKey, Presence.Offline, null, false, null);
    }

    public UserCard? Person(string username) => _people.TryGetValue(username, out var u) ? u : null;

    public string DisplayName(string username, string? fallback = null)
    {
        if (username == Username) return Profile?.DisplayName ?? Me?.Session.DisplayName ?? username;
        if (_people.TryGetValue(username, out var u)) return u.DisplayName;
        foreach (var c in Conversations.Values)
            if (c.Members.FirstOrDefault(m => m.Username == username) is { } m) return m.DisplayName;
        return fallback ?? username;
    }

    public static string FirstName(string name) => name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;

    public async Task<byte[]?> AvatarAsync(string username)
    {
        if (_avatars.TryGetValue(username, out var cached)) return cached;
        bool has = username == Username ? Profile?.HasAvatar == true : Person(username)?.HasAvatar == true;
        if (!has || Api == null) return _avatars[username] = null;
        try { return _avatars[username] = await Api.AvatarAsync(username); }
        catch { return null; }
    }

    public void ForgetAvatar(string username) => _avatars.Remove(username);

    public async Task<UserCard?> LookUpAsync(string username)
    {
        if (Person(username) is { } u) return u;
        if (Api == null) return null;
        try { return _people[username] = await Api.UserAsync(username); }
        catch (SyncApiException) { return null; }
    }

    // ----- Counts for the sidebar -----

    public int UnreadMessages => Conversations.Values.Where(c => !c.Muted).Sum(c => c.Unread);
    public int PendingRequests => Contacts.Count(c => c.State == ContactState.Incoming);
    public int UnheardVoicemail { get; set; }
    public int NewMissedCalls { get; set; }

    // ----- Starting chats -----

    /// <summary>The one-on-one chat with someone (made the first time).</summary>
    public async Task<ConversationSummary> DirectChatAsync(UserCard person)
    {
        var existing = Conversations.Values.FirstOrDefault(c => c.Kind == ConversationKind.Direct && c.Members.Any(m => m.Username == person.Username));
        if (existing != null) return existing;
        var conv = await Keys!.CreateAsync(ConversationKind.Direct, [person]);
        Conversations[conv.Id] = conv;
        ConversationsChanged?.Invoke();
        return conv;
    }

    public async Task<ConversationSummary> GroupAsync(List<UserCard> people, string? title, string kind = ConversationKind.Group)
    {
        var conv = await Keys!.CreateAsync(kind, people, title);
        Conversations[conv.Id] = conv;
        if (title != null) _titles[conv.Id] = title;
        ConversationsChanged?.Invoke();
        return conv;
    }

    public void SetTitleCache(string conversationId, string? title)
    {
        if (title == null) _titles.Remove(conversationId); else _titles[conversationId] = title;
    }

    // ----- Live events -----

    private void OnLive(string type, JsonObject e) => Ui(async () =>
    {
        try { await HandleLive(type, e); }
        catch (Exception ex) when (ex is SyncApiException or JsonException or InvalidOperationException) { /* next event or refresh fixes it */ }
    });

    private static T? Get<T>(JsonObject e, string name) => e[name] is { } n ? n.Deserialize<T>(SyncApiClient.Json) : default;

    private async Task HandleLive(string type, JsonObject e)
    {
        switch (type)
        {
            case LiveTypes.Message:
            {
                var m = Get<MessageEnvelope>(e, "message")!;
                await RefreshConversationAsync(m.ConversationId);
                ConversationsChanged?.Invoke();
                MessageArrived?.Invoke(m);
                break;
            }
            case LiveTypes.MessageEdited:
                MessageEdited?.Invoke(Get<MessageEnvelope>(e, "message")!);
                break;
            case LiveTypes.MessageDeleted:
                MessageDeleted?.Invoke(e["conversationId"]!.GetValue<string>(), e["id"]!.GetValue<string>());
                break;
            case LiveTypes.Typing:
                Typing?.Invoke(e["conversationId"]!.GetValue<string>(), e["username"]!.GetValue<string>());
                break;
            case LiveTypes.Read:
            {
                string conv = e["conversationId"]!.GetValue<string>(), who = e["username"]!.GetValue<string>();
                long seq = e["seq"]!.GetValue<long>();
                if (who == Username) { await RefreshConversationAsync(conv); ConversationsChanged?.Invoke(); }
                else if (Conversations.TryGetValue(conv, out var c))
                    Conversations[conv] = c with { Members = c.Members.Select(m => m.Username == who ? m with { ReadSeq = seq } : m).ToList() };
                ReadChanged?.Invoke(conv, who, seq);
                break;
            }
            case LiveTypes.PresenceChanged:
            {
                var u = Get<UserCard>(e, "user")!;
                if (u.Username == Username) { await RefreshProfileAsync(); break; }
                _people[u.Username] = u;
                ForgetAvatar(u.Username);
                int i = Contacts.FindIndex(c => c.User.Username == u.Username);
                if (i >= 0) Contacts[i] = Contacts[i] with { User = u };
                PresenceChanged?.Invoke(u);
                break;
            }
            case LiveTypes.Contact:
                await RefreshContactsAsync();
                if (e["contact"]?["state"]?.GetValue<string>() == ContactState.Incoming)
                    Notifier.ContactRequest(e["contact"]!["user"]!["displayName"]!.GetValue<string>());
                break;
            case LiveTypes.Conversation:
                await RefreshConversationAsync(e["conversationId"]!.GetValue<string>());
                ConversationsChanged?.Invoke();
                break;
            case LiveTypes.CallRing:
                CallRinging?.Invoke(Get<CallInfo>(e, "call")!);
                break;
            case LiveTypes.CallUpdate:
            {
                var call = Get<CallInfo>(e, "call")!;
                CallUpdated?.Invoke(call);
                if (call.Status is not (CallStatus.Ringing or CallStatus.Active)) CallsChanged?.Invoke();
                break;
            }
            case LiveTypes.Signal:
                Signal?.Invoke(e["callId"]!.GetValue<string>(), e["from"]!.GetValue<string>(), e["fromUser"]!.GetValue<string>(), e["data"]!.DeepClone());
                break;
            case LiveTypes.Meeting:
                MeetingChanged?.Invoke(Get<MeetingInfo>(e, "meeting")!);
                break;
            case LiveTypes.Voicemail:
                VoicemailChanged?.Invoke();
                break;
        }
    }
}
