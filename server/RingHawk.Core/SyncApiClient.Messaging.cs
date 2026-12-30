using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace RingHawk.Core;

// RingHawk's people, chat, calling, meeting and voicemail endpoints. Everything here needs a signed-in Token.
public sealed partial class SyncApiClient
{
    // ----- Me -----

    public Task<ProfileResponse> ProfileAsync(CancellationToken ct = default) => Get<ProfileResponse>("api/v1/me", ct);
    public Task<ProfileResponse> UpdateProfileAsync(ProfileRequest r, CancellationToken ct = default) => Put<ProfileResponse>("api/v1/me", r, ct);
    public Task<ProfileResponse> SetStatusAsync(StatusRequest r, CancellationToken ct = default) => Put<ProfileResponse>("api/v1/me/status", r, ct);
    public Task<ProfileResponse> SetPrivacyAsync(PrivacySettings r, CancellationToken ct = default) => Put<ProfileResponse>("api/v1/me/privacy", r, ct);

    public async Task SetAvatarAsync(byte[]? png, CancellationToken ct = default)
    {
        if (png == null) { using var _ = await Send(new HttpRequestMessage(HttpMethod.Delete, "api/v1/me/avatar"), ct); return; }
        using var content = new ByteArrayContent(png);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var __ = await Send(new HttpRequestMessage(HttpMethod.Put, "api/v1/me/avatar") { Content = content }, ct);
    }

    /// <summary>A person's picture (PNG), or null when they haven't set one.</summary>
    public async Task<byte[]?> AvatarAsync(string username, CancellationToken ct = default)
    {
        try
        {
            using var response = await Send(new HttpRequestMessage(HttpMethod.Get, "api/v1/users/" + Uri.EscapeDataString(username) + "/avatar"), ct);
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound) { return null; }
    }

    // ----- People and contacts -----

    public Task<UserSearchResponse> SearchUsersAsync(string query, CancellationToken ct = default) =>
        Get<UserSearchResponse>("api/v1/users?q=" + Uri.EscapeDataString(query), ct);

    public Task<UserCard> UserAsync(string username, CancellationToken ct = default) => Get<UserCard>("api/v1/users/" + Uri.EscapeDataString(username), ct);

    public Task<List<ContactEntry>> ContactsAsync(CancellationToken ct = default) => Get<List<ContactEntry>>("api/v1/contacts", ct);
    public Task<ContactEntry> AddContactAsync(string username, CancellationToken ct = default) => Post<ContactEntry>("api/v1/contacts", new ContactRequest(username), ct);
    public Task<ContactEntry> AcceptContactAsync(string username, CancellationToken ct = default) => Post<ContactEntry>($"api/v1/contacts/{Esc(username)}/accept", new { }, ct);
    public Task DeclineContactAsync(string username, CancellationToken ct = default) => Delete($"api/v1/contacts/{Esc(username)}", ct);
    public Task RemoveContactAsync(string username, CancellationToken ct = default) => Delete($"api/v1/contacts/{Esc(username)}", ct);
    public Task<ContactEntry> BlockAsync(string username, CancellationToken ct = default) => Post<ContactEntry>($"api/v1/contacts/{Esc(username)}/block", new { }, ct);
    public Task UnblockAsync(string username, CancellationToken ct = default) => Post<JsonElement>($"api/v1/contacts/{Esc(username)}/unblock", new { }, ct);
    public Task<ContactEntry> SetFavoriteAsync(string username, bool favorite, CancellationToken ct = default) =>
        Put<ContactEntry>($"api/v1/contacts/{Esc(username)}/favorite", new FavoriteRequest(favorite), ct);

    // ----- Conversations -----

    public Task<List<ConversationSummary>> ConversationsAsync(CancellationToken ct = default) => Get<List<ConversationSummary>>("api/v1/conversations", ct);
    public Task<ConversationSummary> ConversationAsync(string id, CancellationToken ct = default) => Get<ConversationSummary>($"api/v1/conversations/{Esc(id)}", ct);
    public Task<ConversationSummary> CreateConversationAsync(CreateConversationRequest r, CancellationToken ct = default) => Post<ConversationSummary>("api/v1/conversations", r, ct);
    public Task<ConversationKeysResponse> ConversationKeysAsync(string id, CancellationToken ct = default) => Get<ConversationKeysResponse>($"api/v1/conversations/{Esc(id)}/keys", ct);
    public Task<ConversationSummary> ChangeMembersAsync(string id, MembersRequest r, CancellationToken ct = default) => Post<ConversationSummary>($"api/v1/conversations/{Esc(id)}/members", r, ct);
    public Task<ConversationSummary> SetTitleAsync(string id, string? sealedTitle, CancellationToken ct = default) => Put<ConversationSummary>($"api/v1/conversations/{Esc(id)}/title", new TitleRequest(sealedTitle), ct);
    public Task<ConversationSummary> MuteAsync(string id, bool muted, CancellationToken ct = default) => Put<ConversationSummary>($"api/v1/conversations/{Esc(id)}/mute", new MuteRequest(muted), ct);
    public Task LeaveConversationAsync(string id, CancellationToken ct = default) => Delete($"api/v1/conversations/{Esc(id)}", ct);

    /// <summary>Messages with seq greater than <paramref name="after"/> (oldest first), or before <paramref name="before"/> (newest first).</summary>
    public Task<MessagesResponse> MessagesAsync(string conversationId, long? after = null, long? before = null, int limit = 100, CancellationToken ct = default)
    {
        string q = after != null ? $"after={after}" : before != null ? $"before={before}" : "";
        return Get<MessagesResponse>($"api/v1/conversations/{Esc(conversationId)}/messages?{q}&limit={limit}", ct);
    }

    public Task<SendMessageResponse> SendMessageAsync(string conversationId, SendMessageRequest r, CancellationToken ct = default) =>
        Post<SendMessageResponse>($"api/v1/conversations/{Esc(conversationId)}/messages", r, ct);
    public Task EditMessageAsync(string conversationId, string messageId, string payload, CancellationToken ct = default) =>
        Put<JsonElement>($"api/v1/conversations/{Esc(conversationId)}/messages/{Esc(messageId)}", new EditMessageRequest(payload), ct);
    public Task DeleteMessageAsync(string conversationId, string messageId, CancellationToken ct = default) =>
        Delete($"api/v1/conversations/{Esc(conversationId)}/messages/{Esc(messageId)}", ct);
    public Task MarkReadAsync(string conversationId, long seq, CancellationToken ct = default) =>
        Post<JsonElement>($"api/v1/conversations/{Esc(conversationId)}/read", new ReadRequest(seq), ct);

    /// <summary>Uploads a sealed file to a conversation. Returns its id (use it in the message's FileRef).</summary>
    public async Task<BlobResponse> UploadBlobAsync(string conversationId, string blobId, byte[] sealedBytes, CancellationToken ct = default)
    {
        using var content = new ByteArrayContent(sealedBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await Send(new HttpRequestMessage(HttpMethod.Put, $"api/v1/conversations/{Esc(conversationId)}/blobs/{Esc(blobId)}") { Content = content }, ct);
        return (await response.Content.ReadFromJsonAsync<BlobResponse>(Json, ct))!;
    }

    public async Task<byte[]> DownloadBlobAsync(string blobId, CancellationToken ct = default)
    {
        using var response = await Send(new HttpRequestMessage(HttpMethod.Get, "api/v1/blobs/" + Esc(blobId)), ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    // ----- Calls -----

    public Task<JoinCallResponse> StartCallAsync(StartCallRequest r, CancellationToken ct = default) => Post<JoinCallResponse>("api/v1/calls", r, ct);
    public Task<JoinCallResponse> JoinCallAsync(string callId, CancellationToken ct = default) => Post<JoinCallResponse>($"api/v1/calls/{Esc(callId)}/join", new { }, ct);
    /// <summary>Rings people in the call's conversation who aren't in the call (just added, or who missed it).</summary>
    public Task<CallInfo> RingAsync(string callId, CancellationToken ct = default) => Post<CallInfo>($"api/v1/calls/{Esc(callId)}/ring", new { }, ct);
    public Task DeclineCallAsync(string callId, CancellationToken ct = default) => Post<JsonElement>($"api/v1/calls/{Esc(callId)}/decline", new { }, ct);
    public Task LeaveCallAsync(string callId, CancellationToken ct = default) => Post<JsonElement>($"api/v1/calls/{Esc(callId)}/leave", new { }, ct);
    public Task<CallInfo> CallAsync(string callId, CancellationToken ct = default) => Get<CallInfo>($"api/v1/calls/{Esc(callId)}", ct);
    public Task<CallLogResponse> CallLogAsync(DateTime? before = null, int limit = 50, CancellationToken ct = default) =>
        Get<CallLogResponse>($"api/v1/calls?limit={limit}" + (before is DateTime b ? "&before=" + Uri.EscapeDataString(b.ToUniversalTime().ToString("O")) : ""), ct);
    public Task<List<IceServer>> IceServersAsync(CancellationToken ct = default) => Get<List<IceServer>>("api/v1/calls/ice", ct);
    public Task ClearCallLogAsync(CancellationToken ct = default) => Delete("api/v1/calls", ct);

    // ----- Meetings -----

    public Task<MeetingsResponse> MeetingsAsync(CancellationToken ct = default) => Get<MeetingsResponse>("api/v1/meetings", ct);
    public Task<MeetingInfo> CreateMeetingAsync(CreateMeetingRequest r, CancellationToken ct = default) => Post<MeetingInfo>("api/v1/meetings", r, ct);
    public Task<MeetingInfo> UpdateMeetingAsync(string id, UpdateMeetingRequest r, CancellationToken ct = default) => Put<MeetingInfo>($"api/v1/meetings/{Esc(id)}", r, ct);
    public Task<MeetingInfo> MeetingByCodeAsync(string code, CancellationToken ct = default) => Get<MeetingInfo>("api/v1/meetings/code/" + Esc(code.Trim().ToUpperInvariant()), ct);

    // ----- Voicemail -----

    public Task<VoicemailResponse> VoicemailAsync(CancellationToken ct = default) => Get<VoicemailResponse>("api/v1/voicemail", ct);
    public Task MarkVoicemailHeardAsync(string messageId, bool heard = true, CancellationToken ct = default) =>
        Put<JsonElement>($"api/v1/voicemail/{Esc(messageId)}/heard", new { heard }, ct);
    public Task DeleteVoicemailAsync(string messageId, CancellationToken ct = default) => Delete($"api/v1/voicemail/{Esc(messageId)}", ct);

    // ----- Helpers -----

    private static string Esc(string s) => Uri.EscapeDataString(s);

    private async Task<T> Put<T>(string path, object body, CancellationToken ct)
    {
        using var response = await Send(new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body, body.GetType(), options: Json) }, ct);
        if (response.Content.Headers.ContentLength == 0) return default!;
        return (await response.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    private async Task Delete(string path, CancellationToken ct)
    {
        using var _ = await Send(new HttpRequestMessage(HttpMethod.Delete, path), ct);
    }

    /// <summary>ws(s)://server/api/v1/live for <see cref="LiveClient"/>.</summary>
    public Uri LiveUri => new UriBuilder(BaseAddress) { Scheme = BaseAddress.Scheme == "https" ? "wss" : "ws", Path = BaseAddress.AbsolutePath.TrimEnd('/') + "/api/v1/live" }.Uri;
}
