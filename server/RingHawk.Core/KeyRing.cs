using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace RingHawk.Core;

/// <summary>
/// One signed-in account's view of its conversations' keys: makes new chats (with the key boxed for every member),
/// opens conversation keys as needed (cached per epoch), and seals and opens messages and files. Used by the
/// RingHawk app and by the server's tests, so both do it exactly the same way.
/// </summary>
public sealed class KeyRing(SignedIn me, SyncApiClient api)
{
    private readonly ConcurrentDictionary<(string Conversation, int Epoch), byte[]> _keys = new();

    public SignedIn Me => me;
    public string Username => me.Session.Username;

    /// <summary>A new conversation's request and its key. <paramref name="members"/> are the other people (with their public keys).</summary>
    public (CreateConversationRequest Request, byte[] Key) NewConversation(string kind, IEnumerable<UserCard> members, string? title = null)
    {
        string id = E2E.NewId();
        byte[] key = SyncCrypto.RandomBytes(32);
        var others = members.Where(m => m.Username != Username).DistinctBy(m => m.Username).ToList();
        var wrapped = others.ToDictionary(m => m.Username, m => E2E.WrapConversationKey(m.IdentityKey, key, id, 1));
        wrapped[Username] = E2E.WrapConversationKey(me.IdentityPublic, key, id, 1);
        _keys[(id, 1)] = key;
        return (new CreateConversationRequest(id, kind, others.Select(m => m.Username).ToList(),
            string.IsNullOrWhiteSpace(title) ? null : E2E.SealTitle(key, id, title.Trim()), wrapped), key);
    }

    /// <summary>Creates the conversation on the server. For a one-on-one chat that already exists, returns that one.</summary>
    public async Task<ConversationSummary> CreateAsync(string kind, IEnumerable<UserCard> members, string? title = null, CancellationToken ct = default)
    {
        var (request, _) = NewConversation(kind, members, title);
        return await api.CreateConversationAsync(request, ct);
    }

    /// <summary>The conversation key for an epoch (the current one by default). Fetches older epochs from the server once.</summary>
    public async Task<byte[]> KeyAsync(ConversationSummary conv, int? epoch = null, CancellationToken ct = default)
    {
        int e = epoch ?? conv.Epoch;
        if (_keys.TryGetValue((conv.Id, e), out var cached)) return cached;
        if (e == conv.Epoch && conv.WrappedKey != null)
            return _keys[(conv.Id, e)] = E2E.UnwrapConversationKey(me.IdentityKey, conv.WrappedKey, conv.Id, e);
        var all = await api.ConversationKeysAsync(conv.Id, ct);
        foreach (var k in all.Keys)
            try { _keys[(conv.Id, k.Epoch)] = E2E.UnwrapConversationKey(me.IdentityKey, k.Wrapped, conv.Id, k.Epoch); }
            catch (CryptographicException) { /* a damaged key only hides that epoch's messages */ }
        return _keys.TryGetValue((conv.Id, e), out var found) ? found
            : throw new CryptographicException("This device doesn't have the key for those messages.");
    }

    public async Task<string?> TitleAsync(ConversationSummary conv, CancellationToken ct = default)
    {
        if (conv.SealedTitle == null) return null;
        try { return E2E.OpenTitle(await KeyAsync(conv, ct: ct), conv.Id, conv.SealedTitle); }
        catch (CryptographicException) { return null; }
    }

    // ----- Messages -----

    public async Task<(string Id, SendMessageResponse Sent)> SendAsync(ConversationSummary conv, MessageBody body, string kind = MessageKind.Message,
        List<string>? blobs = null, CancellationToken ct = default)
    {
        string id = E2E.NewId();
        byte[] key = await KeyAsync(conv, ct: ct);
        string payload = E2E.SealMessage(key, conv.Id, id, JsonSerializer.Serialize(body, SyncApiClient.Json));
        var sent = await api.SendMessageAsync(conv.Id, new SendMessageRequest(id, conv.Epoch, payload, kind, blobs), ct);
        return (id, sent);
    }

    public Task<(string Id, SendMessageResponse Sent)> SendTextAsync(ConversationSummary conv, string text, string? replyTo = null, CancellationToken ct = default) =>
        SendAsync(conv, new MessageBody(BodyType.Text, Text: text, ReplyTo: replyTo), ct: ct);

    public async Task EditAsync(ConversationSummary conv, string messageId, MessageBody body, CancellationToken ct = default)
    {
        byte[] key = await KeyAsync(conv, ct: ct);
        await api.EditMessageAsync(conv.Id, messageId, E2E.SealMessage(key, conv.Id, messageId, JsonSerializer.Serialize(body, SyncApiClient.Json)), ct);
    }

    /// <summary>Opens a message. Null when it was deleted or can't be opened on this device.</summary>
    public async Task<MessageBody?> OpenAsync(ConversationSummary conv, MessageEnvelope env, CancellationToken ct = default)
    {
        if (env.Deleted || env.Payload == null) return null;
        try
        {
            byte[] key = await KeyAsync(conv, env.Epoch, ct);
            return JsonSerializer.Deserialize<MessageBody>(E2E.OpenMessage(key, conv.Id, env.Id, env.Payload), SyncApiClient.Json);
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException) { return null; }
    }

    // ----- Files -----

    /// <summary>Seals and uploads a file to a conversation. Put the returned FileRef in the message that shares it.</summary>
    public async Task<FileRef> UploadFileAsync(ConversationSummary conv, string name, string mime, byte[] contents, int? durationSeconds = null,
        bool video = false, CancellationToken ct = default)
    {
        string blobId = E2E.NewId();
        var (sealedBytes, fileKey) = E2E.SealBlob(blobId, contents);
        await api.UploadBlobAsync(conv.Id, blobId, sealedBytes, ct);
        return new FileRef(blobId, name, contents.LongLength, mime, Convert.ToBase64String(fileKey), durationSeconds, video);
    }

    public async Task<byte[]> DownloadFileAsync(FileRef file, CancellationToken ct = default) =>
        E2E.OpenBlob(Convert.FromBase64String(file.Key), file.BlobId, await api.DownloadBlobAsync(file.BlobId, ct));

    /// <summary>Uploads a file and sends it as a message (an image, any file, or voicemail).</summary>
    public async Task<(string Id, FileRef File)> SendFileAsync(ConversationSummary conv, string name, string mime, byte[] contents, string bodyType = BodyType.File,
        string kind = MessageKind.Message, int? durationSeconds = null, bool video = false, string? text = null, CancellationToken ct = default)
    {
        var file = await UploadFileAsync(conv, name, mime, contents, durationSeconds, video, ct);
        var (id, _) = await SendAsync(conv, new MessageBody(bodyType, Text: text, File: file), kind, [file.BlobId], ct);
        return (id, file);
    }

    // ----- Members -----

    /// <summary>Adds and/or removes people from a group, with a new key for everyone who stays.</summary>
    public async Task<ConversationSummary> ChangeMembersAsync(ConversationSummary conv, IEnumerable<UserCard>? add, IEnumerable<string>? remove,
        string? newTitle = null, CancellationToken ct = default)
    {
        var adding = (add ?? []).ToList();
        var removing = (remove ?? []).ToHashSet();
        var stay = conv.Members.Where(m => !removing.Contains(m.Username)).Select(m => (m.Username, m.IdentityKey))
            .Concat(adding.Select(a => (a.Username, a.IdentityKey))).DistinctBy(x => x.Username).ToList();
        int epoch = conv.Epoch + 1;
        byte[] key = SyncCrypto.RandomBytes(32);
        var wrapped = stay.ToDictionary(x => x.Username, x => E2E.WrapConversationKey(x.Username == Username ? me.IdentityPublic : x.IdentityKey, key, conv.Id, epoch));
        string? title = newTitle ?? await TitleAsync(conv, ct);
        var result = await api.ChangeMembersAsync(conv.Id, new MembersRequest(adding.Select(a => a.Username).ToList(), removing.ToList(), epoch, wrapped,
            title == null ? null : E2E.SealTitle(key, conv.Id, title)), ct);
        if (stay.Any(x => x.Username == Username)) _keys[(conv.Id, epoch)] = key;
        return result;
    }

    public async Task<ConversationSummary> RenameAsync(ConversationSummary conv, string? title, CancellationToken ct = default) =>
        await api.SetTitleAsync(conv.Id, string.IsNullOrWhiteSpace(title) ? null : E2E.SealTitle(await KeyAsync(conv, ct: ct), conv.Id, title.Trim()), ct);
}
