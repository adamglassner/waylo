using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RingHawk.Core;
using Xunit;

namespace RingHawk.Server.Tests;

public class E2ETests
{
    private static readonly JsonElement V = JsonDocument.Parse(File.ReadAllText("test-vectors.json")).RootElement;
    private static byte[] B(string name) => Convert.FromBase64String(V.GetProperty(name).GetString()!);
    private static string S(string name) => V.GetProperty(name).GetString()!;

    [Fact]
    public void Matches_the_reference_vectors_for_people()
    {
        string conv = S("conversationId"), msg = S("messageId");
        // Boxing the conversation key for Bob, with the same ephemeral key and nonce, gives the reference bytes
        using var eph = ECDiffieHellman.Create();
        eph.ImportPkcs8PrivateKey(B("ephemeralPrivate"), out _);
        Assert.Equal(S("boxedForBob"), E2E.Box(S("bobPublic"), B("conversationKey"), E2E.ConversationKeyAad(conv, 1), eph, B("boxNonce")));
        // Bob opens it; Alice can't
        Assert.Equal(B("conversationKey"), E2E.UnwrapConversationKey(B("bobPrivate"), S("boxedForBob"), conv, 1));
        Assert.ThrowsAny<CryptographicException>(() => E2E.UnwrapConversationKey(B("alicePrivate"), S("boxedForBob"), conv, 1));
        Assert.ThrowsAny<CryptographicException>(() => E2E.UnwrapConversationKey(B("bobPrivate"), S("boxedForBob"), conv, 2));
        // Messages
        Assert.Equal(S("messagePayload"), SyncCrypto.Seal(B("conversationKey"), Encoding.UTF8.GetBytes(S("message")), E2E.MessageAad(conv, msg), B("messageNonce")));
        Assert.Equal(S("message"), E2E.OpenMessage(B("conversationKey"), conv, msg, S("messagePayload")));
        Assert.ThrowsAny<CryptographicException>(() => E2E.OpenMessage(B("conversationKey"), conv, "00000000000000000000000000000000", S("messagePayload")));
        // The identity key sealed with the data key
        Assert.Equal(S("aliceIdentitySealed"), SyncCrypto.Seal(B("dataKey"), B("alicePrivate"), E2E.IdentityAad, B("identityNonce")));
        Assert.Equal(B("alicePrivate"), E2E.OpenIdentity(B("dataKey"), S("aliceIdentitySealed")));
        Assert.True(E2E.IsValidPublicKey(S("alicePublic")));
        Assert.False(E2E.IsValidPublicKey("bm90IGEga2V5"));
    }

    [Fact]
    public void Boxes_round_trip_files_seal_and_safety_numbers_match()
    {
        var (pub, priv) = E2E.NewIdentity();
        var secret = SyncCrypto.RandomBytes(32);
        Assert.Equal(secret, E2E.Unbox(priv, E2E.Box(pub, secret, "x"), "x"));
        var (sealedFile, fileKey) = E2E.SealBlob("abc", [1, 2, 3, 4]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, E2E.OpenBlob(fileKey, "abc", sealedFile));
        Assert.ThrowsAny<CryptographicException>(() => E2E.OpenBlob(fileKey, "abd", sealedFile));
        var (other, _) = E2E.NewIdentity();
        string n = E2E.SafetyNumber(pub, other);
        Assert.Equal(n, E2E.SafetyNumber(other, pub));
        Assert.Equal(12 * 5 + 11, n.Length);
    }
}

/// <summary>A test user: an API client, its keys and a live connection that records every event.</summary>
public sealed class Person : IAsyncDisposable
{
    public required SyncApiClient Api { get; init; }
    public required SignedIn SignedIn { get; init; }
    public required KeyRing Keys { get; init; }
    public LiveClient? Live { get; private set; }
    public readonly ConcurrentQueue<(string Type, JsonObject Data)> Events = new();
    public string Name => SignedIn.Session.Username;
    public string SessionId => SignedIn.Session.SessionId!;

    public static async Task<Person> Create(TestServer s, string name, string? displayName = null)
    {
        var api = s.Api();
        var (signed, _) = await SyncAccount.RegisterAsync(api, name, name + "-password-1", await s.Invite(name), new DeviceInfo(name.ToUpper() + "-PC", "Windows", "0.2.0"),
            100_000, displayName: displayName);
        return new Person { Api = api, SignedIn = signed, Keys = new KeyRing(signed, api) };
    }

    public async Task Connect(TestServer s)
    {
        var connected = new TaskCompletionSource();
        Live = new LiveClient(async ct =>
        {
            var client = s.Factory.Server.CreateWebSocketClient();
            client.ConfigureRequest = r => r.Headers.Authorization = "Bearer " + Api.Token;
            return await client.ConnectAsync(new Uri("ws://localhost/api/v1/live"), ct);
        });
        Live.Event += (type, data) => Events.Enqueue((type, data));
        Live.Connected += _ => connected.TrySetResult();
        Live.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Waits for an event of a type that matches (and removes it from the queue).</summary>
    public async Task<JsonObject> WaitFor(string type, Func<JsonObject, bool>? match = null, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            foreach (var e in Events.ToArray())
                if (e.Type == type && (match == null || match(e.Data)))
                    return e.Data;
            await Task.Delay(25);
        }
        throw new TimeoutException($"{Name} never got a \"{type}\" event. Got: {string.Join(", ", Events.Select(e => e.Type))}");
    }

    public void Clear() => Events.Clear();

    public async ValueTask DisposeAsync()
    {
        if (Live != null) await Live.DisposeAsync();
        Api.Dispose();
    }
}

public class MessagingTests : IAsyncLifetime
{
    private readonly TestServer _s = new();
    private Person _alice = null!, _bob = null!, _carol = null!;

    public async Task InitializeAsync()
    {
        _alice = await Person.Create(_s, "alice", "Alice Smith");
        _bob = await Person.Create(_s, "bob", "Bob");
        _carol = await Person.Create(_s, "carol");
    }

    public async Task DisposeAsync()
    {
        foreach (var p in new[] { _alice, _bob, _carol }) await p.DisposeAsync();
        _s.Dispose();
    }

    private async Task Befriend(Person a, Person b)
    {
        await a.Api.AddContactAsync(b.Name);
        await b.Api.AcceptContactAsync(a.Name);
    }

    [Fact]
    public async Task Contact_requests_accept_favorite_search_and_block()
    {
        await _alice.Connect(_s);
        await _bob.Connect(_s);

        var sent = await _alice.Api.AddContactAsync("bob");
        Assert.Equal(ContactState.Outgoing, sent.State);
        var request = await _bob.WaitFor(LiveTypes.Contact, e => e["contact"]?["state"]?.GetValue<string>() == ContactState.Incoming);
        Assert.Equal("alice", request["contact"]!["user"]!["username"]!.GetValue<string>());
        Assert.Equal("Alice Smith", (await _bob.Api.ContactsAsync()).Single().User.DisplayName);

        var accepted = await _bob.Api.AcceptContactAsync("alice");
        Assert.Equal(ContactState.Accepted, accepted.State);
        Assert.Equal(ContactState.Accepted, (await _alice.Api.ContactsAsync()).Single().State);
        // Both are connected, so each sees the other as available
        Assert.Equal(Presence.Available, (await _alice.Api.ContactsAsync()).Single().User.Presence);

        // Status changes reach contacts
        _alice.Clear();
        await _bob.Api.SetStatusAsync(new StatusRequest(Presence.Busy, "In a meeting"));
        var p = await _alice.WaitFor(LiveTypes.PresenceChanged, e => e["user"]?["username"]?.GetValue<string>() == "bob" && e["user"]?["presence"]?.GetValue<string>() == Presence.Busy);
        Assert.Equal("In a meeting", p["user"]!["statusMessage"]!.GetValue<string>());

        Assert.True((await _alice.Api.SetFavoriteAsync("bob", true)).Favorite);

        // Search: by username start and display name; carol hides herself, but her exact name still finds her
        Assert.Contains((await _carol.Api.SearchUsersAsync("ali")).Users, u => u.Username == "alice");
        Assert.Contains((await _carol.Api.SearchUsersAsync("smith")).Users, u => u.Username == "alice");
        await _carol.Api.SetPrivacyAsync(new PrivacySettings(PrivacySettings.ContactsOnly, true, Discoverable: false));
        Assert.DoesNotContain((await _alice.Api.SearchUsersAsync("car")).Users, u => u.Username == "carol");
        Assert.Contains((await _alice.Api.SearchUsersAsync("carol")).Users, u => u.Username == "carol");

        // Blocking: carol blocks alice → alice can't find or add her
        await _carol.Api.BlockAsync("alice");
        Assert.DoesNotContain((await _alice.Api.SearchUsersAsync("carol")).Users, u => u.Username == "carol");
        var cant = await Assert.ThrowsAsync<SyncApiException>(() => _alice.Api.AddContactAsync("carol"));
        Assert.Equal("cant_add", cant.Error);
        await _carol.Api.UnblockAsync("alice");
        Assert.Equal(ContactState.Outgoing, (await _alice.Api.AddContactAsync("carol")).State);
        await _carol.Api.DeclineContactAsync("alice");
        Assert.DoesNotContain(await _alice.Api.ContactsAsync(), c => c.User.Username == "carol");
    }

    [Fact]
    public async Task Direct_chat_is_end_to_end_encrypted_and_live()
    {
        await Befriend(_alice, _bob);
        await _bob.Connect(_s);
        var bobCard = await _alice.Api.UserAsync("bob");
        var chat = await _alice.Keys.CreateAsync(ConversationKind.Direct, [bobCard]);
        Assert.Equal(2, chat.Members.Count);

        // A second "create" for the same pair gives back the same chat
        var again = await _alice.Keys.CreateAsync(ConversationKind.Direct, [bobCard]);
        Assert.Equal(chat.Id, again.Id);

        var (id, sent) = await _alice.Keys.SendTextAsync(chat, "Hi Bob! Call at 7:30 PM?");
        Assert.Equal(1, sent.Seq);
        var live = await _bob.WaitFor(LiveTypes.Message);
        var env = live["message"].Deserialize<MessageEnvelope>(SyncApiClient.Json)!;
        Assert.Equal(id, env.Id);
        Assert.Equal("alice", env.Sender);
        // The server only has sealed text
        Assert.DoesNotContain("Hi Bob", env.Payload!);

        var bobsChat = (await _bob.Api.ConversationsAsync()).Single();
        Assert.Equal(1, bobsChat.Unread);
        var body = await _bob.Keys.OpenAsync(bobsChat, env);
        Assert.Equal("Hi Bob! Call at 7:30 PM?", body!.Text);

        // Typing and read receipts
        _alice.Clear();
        await _alice.Connect(_s);
        await _bob.Live!.SendTypingAsync(chat.Id);
        await _alice.WaitFor(LiveTypes.Typing, e => e["username"]?.GetValue<string>() == "bob");
        await _bob.Api.MarkReadAsync(chat.Id, 1);
        await _alice.WaitFor(LiveTypes.Read, e => e["seq"]?.GetValue<long>() == 1);
        Assert.Equal(0, (await _bob.Api.ConversationAsync(chat.Id)).Unread);
        Assert.Equal(1, (await _alice.Api.ConversationAsync(chat.Id)).Members.Single(m => m.Username == "bob").ReadSeq);

        // Edit and delete
        await _alice.Keys.EditAsync(chat, id, new MessageBody(BodyType.Text, Text: "Hi Bob! Call at 8:00 PM?"));
        var edited = (await _bob.Api.MessagesAsync(chat.Id)).Messages.Single();
        Assert.NotNull(edited.EditedAt);
        Assert.Equal("Hi Bob! Call at 8:00 PM?", (await _bob.Keys.OpenAsync(bobsChat, edited))!.Text);
        await Assert.ThrowsAsync<SyncApiException>(() => _bob.Api.DeleteMessageAsync(chat.Id, id)); // not his
        await _alice.Api.DeleteMessageAsync(chat.Id, id);
        Assert.True((await _bob.Api.MessagesAsync(chat.Id)).Messages.Single().Deleted);

        // Files: sealed, and only members can download
        var (_, file) = await _alice.Keys.SendFileAsync(chat, "trip-itinerary.pdf", "application/pdf", Encoding.UTF8.GetBytes("%PDF-1.4 sample"));
        var fileMsg = (await _bob.Api.MessagesAsync(chat.Id, after: 1)).Messages.Single();
        var fileBody = await _bob.Keys.OpenAsync(bobsChat, fileMsg);
        Assert.Equal("trip-itinerary.pdf", fileBody!.File!.Name);
        Assert.Equal("%PDF-1.4 sample", Encoding.UTF8.GetString(await _bob.Keys.DownloadFileAsync(fileBody.File)));
        var outsider = await Assert.ThrowsAsync<SyncApiException>(() => _carol.Api.DownloadBlobAsync(file.BlobId));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, outsider.Status);
        await Assert.ThrowsAsync<SyncApiException>(() => _carol.Api.MessagesAsync(chat.Id));

        // Paging: before / after
        for (int i = 0; i < 5; i++) await _alice.Keys.SendTextAsync(chat, $"Message {i}");
        var page = await _bob.Api.MessagesAsync(chat.Id, before: 7, limit: 3);
        Assert.Equal(new long[] { 6, 5, 4 }, page.Messages.Select(m => m.Seq).ToArray());
        Assert.True(page.More);
    }

    [Fact]
    public async Task Strangers_need_permission_and_blocks_stop_messages()
    {
        var carolCard = await _alice.Api.UserAsync("carol");
        var refused = await Assert.ThrowsAsync<SyncApiException>(() => _alice.Keys.CreateAsync(ConversationKind.Direct, [carolCard]));
        Assert.Equal("not_allowed", refused.Error);
        // Carol allows anyone to message and call her
        await _carol.Api.SetPrivacyAsync(new PrivacySettings(PrivacySettings.Everyone, false, true));
        var chat = await _alice.Keys.CreateAsync(ConversationKind.Direct, [carolCard]);
        await _alice.Keys.SendTextAsync(chat, "Hello stranger");

        await _carol.Api.BlockAsync("alice");
        var blocked = await Assert.ThrowsAsync<SyncApiException>(() => _alice.Keys.SendTextAsync(chat, "Still there?"));
        Assert.Equal("not_allowed", blocked.Error);
        var noCall = await Assert.ThrowsAsync<SyncApiException>(() => _alice.Api.StartCallAsync(new StartCallRequest(chat.Id, false, null)));
        Assert.Equal("not_allowed", noCall.Error);
    }

    [Fact]
    public async Task Groups_rekey_when_people_change()
    {
        await Befriend(_alice, _bob);
        await Befriend(_alice, _carol);
        var group = await _alice.Keys.CreateAsync(ConversationKind.Group, [await _alice.Api.UserAsync("bob"), await _alice.Api.UserAsync("carol")], "Game Night Crew");
        Assert.Equal(3, group.Members.Count);
        Assert.Equal("Game Night Crew", await _bob.Keys.TitleAsync(await _bob.Api.ConversationAsync(group.Id)));
        await _alice.Keys.SendTextAsync(group, "Friday?");

        // Only the owner removes others; removing starts epoch 2 that carol doesn't get
        var bobView = await _bob.Api.ConversationAsync(group.Id);
        await Assert.ThrowsAsync<SyncApiException>(() => _bob.Keys.ChangeMembersAsync(bobView, null, ["carol"]));
        var after = await _alice.Keys.ChangeMembersAsync(group, null, ["carol"]);
        Assert.Equal(2, after.Epoch);
        Assert.Equal(2, after.Members.Count);
        await Assert.ThrowsAsync<SyncApiException>(() => _carol.Api.ConversationAsync(group.Id));
        await _alice.Keys.SendTextAsync(after, "Just us now");

        // Bob reads both epochs: the old message with the old key, the new one with the new key
        var bobNow = await _bob.Api.ConversationAsync(group.Id);
        var msgs = (await _bob.Api.MessagesAsync(group.Id)).Messages;
        Assert.Equal(new[] { "Friday?", "Just us now" }, await Task.WhenAll(msgs.Select(async m => (await _bob.Keys.OpenAsync(bobNow, m))!.Text!)));
        Assert.Equal("Game Night Crew", await _bob.Keys.TitleAsync(bobNow));

        // Sending with an old epoch is refused
        var stale = await Assert.ThrowsAsync<SyncApiException>(() => _bob.Keys.SendTextAsync(bobView, "old key"));
        Assert.Equal("stale_epoch", stale.Error);

        // Leaving
        await _bob.Api.LeaveConversationAsync(group.Id);
        Assert.Empty(await _bob.Api.ConversationsAsync());
    }

    [Fact]
    public async Task Calls_ring_answer_relay_signals_and_end_up_in_history()
    {
        await Befriend(_alice, _bob);
        await _alice.Connect(_s);
        await _bob.Connect(_s);
        var chat = await _alice.Keys.CreateAsync(ConversationKind.Direct, [await _alice.Api.UserAsync("bob")]);

        var started = await _alice.Api.StartCallAsync(new StartCallRequest(chat.Id, true, null));
        Assert.Equal(CallStatus.Ringing, started.Call.Status);
        Assert.Contains(started.IceServers, s => s.Urls.Any(u => u.StartsWith("stun:")));
        var ring = await _bob.WaitFor(LiveTypes.CallRing);
        Assert.Equal(started.Call.Id, ring["call"]!["id"]!.GetValue<string>());
        Assert.True(ring["call"]!["video"]!.GetValue<bool>());

        // Presence: alice is busy while in a call
        Assert.Equal(Presence.Busy, (await _bob.Api.UserAsync("alice")).Presence);

        var joined = await _bob.Api.JoinCallAsync(started.Call.Id);
        Assert.Equal(CallStatus.Active, joined.Call.Status);
        Assert.Equal(2, joined.Call.Participants.Count);
        await _alice.WaitFor(LiveTypes.CallUpdate, e => e["call"]?["status"]?.GetValue<string>() == CallStatus.Active);

        // WebRTC offer/answer pass between the two devices
        await _alice.Live!.SendSignalAsync(started.Call.Id, _bob.SessionId, new JsonObject { ["sdp"] = "v=0 offer", ["kind"] = "offer" });
        var sig = await _bob.WaitFor(LiveTypes.Signal);
        Assert.Equal(_alice.SessionId, sig["from"]!.GetValue<string>());
        Assert.Equal("offer", sig["data"]!["kind"]!.GetValue<string>());
        // …but not to devices outside the call
        _carol.Clear();
        await _carol.Connect(_s);
        await _alice.Live.SendSignalAsync(started.Call.Id, _carol.SessionId, new JsonObject { ["x"] = 1 });
        await _alice.WaitFor(LiveTypes.Error);

        await _bob.Api.LeaveCallAsync(started.Call.Id);
        await _alice.WaitFor(LiveTypes.CallUpdate, e => e["call"]?["status"]?.GetValue<string>() == CallStatus.Ended);
        var history = await _alice.Api.CallLogAsync();
        var entry = history.Calls.Single();
        Assert.Equal(CallStatus.Ended, entry.Status);
        Assert.NotNull(entry.AnsweredAt);
        Assert.Equal(2, entry.Participants.Count);
        Assert.Single((await _bob.Api.CallLogAsync()).Calls);
        await _bob.Api.ClearCallLogAsync();
        Assert.Empty((await _bob.Api.CallLogAsync()).Calls);
        Assert.Single((await _alice.Api.CallLogAsync()).Calls);
    }

    [Fact]
    public async Task People_added_to_a_group_during_a_call_can_be_rung()
    {
        await Befriend(_alice, _bob);
        await Befriend(_alice, _carol);
        await _alice.Connect(_s);
        await _bob.Connect(_s);
        await _carol.Connect(_s);
        var group = await _alice.Keys.CreateAsync(ConversationKind.Group, [await _alice.Api.UserAsync("bob")], "Cousins");
        var started = await _alice.Api.StartCallAsync(new StartCallRequest(group.Id, false, null));
        await _bob.WaitFor(LiveTypes.CallRing);
        await _bob.Api.JoinCallAsync(started.Call.Id);

        // Carol isn't in the group yet: she can't join, and ringing doesn't reach her
        await Assert.ThrowsAsync<SyncApiException>(() => _carol.Api.JoinCallAsync(started.Call.Id));
        // Only people in the call can ring
        var outsider = await Assert.ThrowsAsync<SyncApiException>(() => _carol.Api.RingAsync(started.Call.Id));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, outsider.Status);

        await _alice.Keys.ChangeMembersAsync(group, [await _alice.Api.UserAsync("carol")], null);
        _carol.Clear();
        await _alice.Api.RingAsync(started.Call.Id);
        var ring = await _carol.WaitFor(LiveTypes.CallRing);
        Assert.Equal(started.Call.Id, ring["call"]!["id"]!.GetValue<string>());
        var joined = await _carol.Api.JoinCallAsync(started.Call.Id);
        Assert.Equal(3, joined.Call.Participants.Count);
        Assert.Single((await _carol.Api.CallLogAsync()).Calls);
    }

    [Fact]
    public async Task Unanswered_calls_are_missed_then_voicemail_is_left()
    {
        var ring = Calls.RingTime;
        Calls.RingTime = TimeSpan.FromSeconds(1);
        try
        {
            await Befriend(_alice, _bob);
            await _alice.Connect(_s);
            var chat = await _alice.Keys.CreateAsync(ConversationKind.Direct, [await _alice.Api.UserAsync("bob")]);
            var call = await _alice.Api.StartCallAsync(new StartCallRequest(chat.Id, false, null));
            await _alice.WaitFor(LiveTypes.CallUpdate, e => e["call"]?["status"]?.GetValue<string>() == CallStatus.Missed, 5);
            Assert.Equal(CallStatus.Missed, (await _bob.Api.CallLogAsync()).Calls.Single().Status);

            // Alice leaves a voicemail (a recorded clip, sealed like any file)
            await _bob.Connect(_s);
            byte[] clip = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
            var (vmId, _) = await _alice.Keys.SendFileAsync(chat, "voicemail.webm", "audio/webm", clip, BodyType.Voicemail, MessageKind.Voicemail, durationSeconds: 12);
            await _bob.WaitFor(LiveTypes.Voicemail);
            var vm = (await _bob.Api.VoicemailAsync()).Voicemail.Single();
            Assert.False(vm.Heard);
            Assert.Equal(vmId, vm.Message.Id);
            var bobsChat = await _bob.Api.ConversationAsync(chat.Id);
            var body = await _bob.Keys.OpenAsync(bobsChat, vm.Message);
            Assert.Equal(12, body!.File!.DurationSeconds);
            Assert.Equal(clip, await _bob.Keys.DownloadFileAsync(body.File));
            Assert.Empty((await _alice.Api.VoicemailAsync()).Voicemail); // it's Bob's, not Alice's

            await _bob.Api.MarkVoicemailHeardAsync(vmId);
            Assert.True((await _bob.Api.VoicemailAsync()).Voicemail.Single().Heard);
            await _bob.Api.DeleteVoicemailAsync(vmId);
            Assert.Empty((await _bob.Api.VoicemailAsync()).Voicemail);

            // Declined calls end right away
            var second = await _alice.Api.StartCallAsync(new StartCallRequest(chat.Id, true, null));
            await _bob.Api.DeclineCallAsync(second.Call.Id);
            await _alice.WaitFor(LiveTypes.CallUpdate, e => e["call"]?["status"]?.GetValue<string>() == CallStatus.Declined);
        }
        finally { Calls.RingTime = ring; }
    }

    [Fact]
    public async Task Meetings_have_codes_and_a_call_that_does_not_ring()
    {
        await Befriend(_alice, _bob);
        await Befriend(_alice, _carol);
        await _bob.Connect(_s);
        var chat = await _alice.Keys.CreateAsync(ConversationKind.Meeting, [await _alice.Api.UserAsync("bob"), await _alice.Api.UserAsync("carol")], "Weekend planning");
        var meeting = await _alice.Api.CreateMeetingAsync(new CreateMeetingRequest(chat.Id, DateTime.UtcNow.AddHours(2), 60));
        Assert.Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}$", meeting.Code);
        await _bob.WaitFor(LiveTypes.Meeting);
        Assert.Equal(meeting.Id, (await _bob.Api.MeetingByCodeAsync(meeting.Code.ToLowerInvariant())).Id);
        var bobsMeetingChat = await _bob.Api.ConversationAsync(chat.Id);
        Assert.Equal("Weekend planning", await _bob.Keys.TitleAsync(bobsMeetingChat));

        // Only the host changes it
        await Assert.ThrowsAsync<SyncApiException>(() => _bob.Api.UpdateMeetingAsync(meeting.Id, new UpdateMeetingRequest(null, 30, null)));
        Assert.Equal(90, (await _alice.Api.UpdateMeetingAsync(meeting.Id, new UpdateMeetingRequest(null, 90, null))).DurationMinutes);

        // Starting the meeting doesn't ring; people join, and it continues until the last one leaves
        await _alice.Connect(_s);
        var call = await _alice.Api.StartCallAsync(new StartCallRequest(chat.Id, true, meeting.Id));
        Assert.Equal(CallStatus.Active, call.Call.Status);
        await _bob.WaitFor(LiveTypes.CallUpdate);
        Assert.DoesNotContain(_bob.Events, e => e.Type == LiveTypes.CallRing);
        Assert.Equal(call.Call.Id, (await _bob.Api.MeetingsAsync()).Meetings.Single().ActiveCallId);
        await _bob.Api.JoinCallAsync(call.Call.Id);
        await _carol.Connect(_s);
        Assert.Equal(3, (await _carol.Api.JoinCallAsync(call.Call.Id)).Call.Participants.Count);
        await _alice.Api.LeaveCallAsync(call.Call.Id);
        Assert.Equal(CallStatus.Active, (await _bob.Api.CallAsync(call.Call.Id)).Status);
        await _bob.Api.LeaveCallAsync(call.Call.Id);
        await _carol.Api.LeaveCallAsync(call.Call.Id);
        Assert.Equal(CallStatus.Ended, (await _bob.Api.CallAsync(call.Call.Id)).Status);

        Assert.True((await _alice.Api.UpdateMeetingAsync(meeting.Id, new UpdateMeetingRequest(null, null, true))).Canceled);
    }

    [Fact]
    public async Task Signing_out_closes_the_live_connection_and_profiles_update()
    {
        await _alice.Connect(_s);
        var signedOut = new TaskCompletionSource();
        _alice.Live!.SignedOut += () => signedOut.TrySetResult();
        var profile = await _alice.Api.UpdateProfileAsync(new ProfileRequest("  Alice S.  ", "Back at 3:00 PM"));
        Assert.Equal("Alice S.", profile.DisplayName);
        Assert.Equal("Back at 3:00 PM", profile.StatusMessage);
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 0];
        await _alice.Api.SetAvatarAsync(png);
        Assert.Equal(png, await _bob.Api.AvatarAsync("alice"));

        // Admin overview counts live connections
        using (var admin = await _s.Admin())
        {
            var o = await admin.GetFromJsonAsync<JsonElement>("/admin/api/overview");
            Assert.Equal(1, o.GetProperty("onlineUsers").GetInt32());
            (await admin.PutAsJsonAsync("/admin/api/settings", new { turnServers = "turn:relay.example.com:3478", turnUsername = "rh", turnPassword = "secret" })).EnsureSuccessStatusCode();
            var bad = await admin.PutAsJsonAsync("/admin/api/settings", new { stunServers = "not a server" });
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        }
        var ice = await _alice.Api.IceServersAsync();
        Assert.Contains(ice, s => s.Urls.Contains("turn:relay.example.com:3478") && s.Credential == "secret");

        await _alice.Api.LogoutAsync();
        await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
