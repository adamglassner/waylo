using Microsoft.Data.Sqlite;
using RingHawk.Core;

namespace RingHawk.Server;

/// <summary>
/// Conversations (one-on-one, groups, meeting chats), their sealed keys and messages, shared files and voicemail.
/// Every message gets the conversation's next sequence number; devices load "after N" to catch up. The server only
/// checks who may read and write; the contents are sealed end to end (see RingHawk.Core.E2E).
/// </summary>
public sealed class Chats(Db db, ServerConfig config, LiveHub live, People people)
{
    private string BlobFolder => Path.Combine(config.DataFolder, "blobs");

    // ----- Conversations -----

    public List<ConversationSummary> List(SessionUser me)
    {
        using var c = db.Open();
        var ids = Db.Query(c, """
            SELECT c.id FROM conversations c JOIN conversation_members m ON m.conversation_id = c.id
            WHERE m.user_id = $me ORDER BY COALESCE(c.last_at, c.created_at) DESC
            """, r => r.GetString(0), new { me = me.UserId });
        return ids.Select(id => Summary(c, id, me.UserId)!).ToList();
    }

    public ConversationSummary Get(SessionUser me, string id)
    {
        using var c = db.Open();
        RequireMember(c, id, me.UserId);
        return Summary(c, id, me.UserId)!;
    }

    private ConversationSummary? Summary(SqliteConnection c, string id, long me)
    {
        var conv = Db.Query(c, "SELECT kind, sealed_title, epoch, last_seq, last_at, last_sender_id, created_at FROM conversations WHERE id = $id",
            r => (Kind: r.GetString(0), Title: r.IsDBNull(1) ? null : r.GetString(1), Epoch: r.GetInt32(2), LastSeq: r.GetInt64(3), LastAt: Db.Date(r, 4),
                LastSender: r.IsDBNull(5) ? (long?)null : r.GetInt64(5), Created: Db.Date(r, 6)!.Value), new { id });
        if (conv.Count == 0) return null;
        var x = conv[0];
        var members = Db.Query(c, """
            SELECT u.id, u.username, COALESCE(u.display_name, u.username), COALESCE(u.identity_public, ''), m.read_seq, m.role, u.read_receipts
            FROM conversation_members m JOIN users u ON u.id = m.user_id WHERE m.conversation_id = $id ORDER BY m.joined_at
            """, r => (Id: r.GetInt64(0), Info: new MemberInfo(r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(6) != 0 || r.GetInt64(0) == me ? r.GetInt64(4) : 0, r.GetString(5))),
            new { id });
        var mine = Db.Query(c, "SELECT read_seq, muted, joined_seq FROM conversation_members WHERE conversation_id = $id AND user_id = $me",
            r => (Read: r.GetInt64(0), Muted: r.GetInt64(1) != 0, Joined: r.GetInt64(2)), new { id, me })[0];
        string? wrapped = Db.Scalar(c, "SELECT wrapped FROM conversation_keys WHERE conversation_id = $id AND epoch = $e AND user_id = $me",
            new { id, e = x.Epoch, me }) as string;
        long unread = (long)Db.Scalar(c, """
            SELECT COUNT(*) FROM messages WHERE conversation_id = $id AND seq > $read AND seq > $joined AND deleted = 0 AND COALESCE(sender_id, 0) <> $me
            """, new { id, read = mine.Read, joined = mine.Joined, me })!;
        string? lastSender = x.LastSender is long ls ? members.FirstOrDefault(m => m.Id == ls).Info?.Username ?? people.NameOf(ls) : null;
        return new ConversationSummary(id, x.Kind, x.Title, x.Epoch, wrapped, members.Select(m => m.Info).ToList(), x.LastSeq, x.LastAt, lastSender,
            mine.Read, (int)unread, mine.Muted, x.Created);
    }

    public ConversationSummary Create(SessionUser me, CreateConversationRequest r)
    {
        if (!IsId(r.Id)) throw Bad("Conversation ids are 32 lowercase hex characters.");
        if (r.Kind is not (ConversationKind.Direct or ConversationKind.Group or ConversationKind.Meeting)) throw Bad("Unknown kind.");
        var others = (r.Members ?? []).Select(n => Protocol.NormalizeUsername(n) ?? throw Bad($"\"{n}\" isn't a username."))
            .Where(n => n != me.Username).Distinct().ToList();
        if (others.Count + 1 > Protocol.MaxGroupMembers) throw Bad($"Chats can have up to {Protocol.MaxGroupMembers} people.");
        var ids = others.Select(n => (Name: n, Id: people.IdOf(n) ?? throw new ApiProblem(404, "not_found", $"There's no one called {n} on this server."))).ToList();

        string? directKey = null;
        if (r.Kind == ConversationKind.Direct)
        {
            if (ids.Count != 1) throw Bad("A one-on-one chat has exactly one other person.");
            long them = ids[0].Id;
            if (!people.CanReach(me.UserId, them) && !people.AreContacts(me.UserId, them))
                throw new ApiProblem(403, "not_allowed", "You can only message people in your contacts (they can allow messages from anyone in their privacy settings).");
            directKey = $"{Math.Min(me.UserId, them)}:{Math.Max(me.UserId, them)}";
            using var check = db.Open();
            if (Db.Scalar(check, "SELECT id FROM conversations WHERE direct_key = $k", new { k = directKey }) is string existing)
                return Summary(check, existing, me.UserId)!; // one chat per pair: use the one that's there
        }
        else
        {
            foreach (var (name, id) in ids)
                if (!people.AreContacts(me.UserId, id))
                    throw new ApiProblem(403, "not_allowed", $"{name} isn't in your contacts. Add them before putting them in a group.");
        }

        var memberIds = ids.Select(x => x.Id).Append(me.UserId).ToList();
        var memberNames = ids.Select(x => x.Name).Append(me.Username).ToList();
        CheckKeys(r.WrappedKeys, memberNames);
        if (r.SealedTitle != null) RequireSealed(r.SealedTitle, "sealedTitle");

        using var c = db.Open();
        using var tx = c.BeginTransaction();
        if (Db.Scalar(c, "SELECT 1 FROM conversations WHERE id = $id", new { id = r.Id }, tx) != null)
            throw new ApiProblem(409, "exists", "A conversation with that id already exists.");
        string now = Db.Now();
        Db.Exec(c, "INSERT INTO conversations(id, kind, direct_key, sealed_title, epoch, created_by, created_at) VALUES($id, $kind, $dk, $t, 1, $me, $now)",
            new { id = r.Id, kind = r.Kind, dk = directKey, t = r.SealedTitle, me = me.UserId, now }, tx);
        for (int i = 0; i < memberIds.Count; i++)
        {
            Db.Exec(c, "INSERT INTO conversation_members(conversation_id, user_id, role, joined_at) VALUES($id, $u, $role, $now)",
                new { id = r.Id, u = memberIds[i], role = memberIds[i] == me.UserId ? "owner" : "member", now }, tx);
            Db.Exec(c, "INSERT INTO conversation_keys(conversation_id, epoch, user_id, wrapped) VALUES($id, 1, $u, $w)",
                new { id = r.Id, u = memberIds[i], w = r.WrappedKeys[memberNames[i]] }, tx);
        }
        tx.Commit();
        live.ToUsers(memberIds, LiveTypes.Conversation, new { conversationId = r.Id });
        return Summary(c, r.Id, me.UserId)!;
    }

    public ConversationKeysResponse Keys(SessionUser me, string id)
    {
        using var c = db.Open();
        RequireMember(c, id, me.UserId);
        return new ConversationKeysResponse(Db.Query(c, "SELECT epoch, wrapped FROM conversation_keys WHERE conversation_id = $id AND user_id = $me ORDER BY epoch",
            r => new ConversationKey(r.GetInt32(0), r.GetString(1)), new { id, me = me.UserId }));
    }

    /// <summary>Adds or removes people. That starts a new key epoch, boxed for everyone who stays (see PROTOCOL.md).</summary>
    public ConversationSummary ChangeMembers(SessionUser me, string id, MembersRequest r)
    {
        using var c = db.Open();
        RequireMember(c, id, me.UserId);
        var (kind, epoch) = KindAndEpoch(c, id);
        if (kind == ConversationKind.Direct) throw Bad("People can't be added to a one-on-one chat. Start a group instead.");
        if (r.NewEpoch != epoch + 1) throw new ApiProblem(409, "stale_epoch", "This chat changed meanwhile. Reload it and try again.");
        bool isOwner = (Db.Scalar(c, "SELECT role FROM conversation_members WHERE conversation_id = $id AND user_id = $me", new { id, me = me.UserId }) as string) == "owner";

        var current = MemberIds(c, id).ToHashSet();
        var add = (r.Add ?? []).Select(n => people.IdOf(n) ?? throw new ApiProblem(404, "not_found", $"There's no one called {n}.")).Where(x => !current.Contains(x)).ToList();
        var remove = (r.Remove ?? []).Select(n => people.IdOf(n) ?? throw new ApiProblem(404, "not_found", $"There's no one called {n}.")).Where(current.Contains).ToList();
        if (remove.Any(x => x != me.UserId) && !isOwner) throw new ApiProblem(403, "not_allowed", "Only the person who made the group can remove people.");
        foreach (var a in add)
            if (!people.AreContacts(me.UserId, a)) throw new ApiProblem(403, "not_allowed", $"{people.NameOf(a)} isn't in your contacts.");
        var after = current.Union(add).Except(remove).ToList();
        if (after.Count > Protocol.MaxGroupMembers) throw Bad($"Chats can have up to {Protocol.MaxGroupMembers} people.");
        if (after.Count == 0) throw Bad("Someone has to stay in the chat.");
        CheckKeys(r.WrappedKeys, after.Select(people.NameOf).ToList());
        if (r.SealedTitle != null) RequireSealed(r.SealedTitle, "sealedTitle");

        using (var tx = c.BeginTransaction())
        {
            long lastSeq = (long)Db.Scalar(c, "SELECT last_seq FROM conversations WHERE id = $id", new { id }, tx)!;
            foreach (var x in remove)
                Db.Exec(c, "DELETE FROM conversation_members WHERE conversation_id = $id AND user_id = $u", new { id, u = x }, tx);
            foreach (var x in add)
                Db.Exec(c, "INSERT INTO conversation_members(conversation_id, user_id, role, joined_seq, read_seq, joined_at) VALUES($id, $u, 'member', $s, $s, $now)",
                    new { id, u = x, s = lastSeq, now = Db.Now() }, tx);
            foreach (var x in after)
                Db.Exec(c, "INSERT INTO conversation_keys(conversation_id, epoch, user_id, wrapped) VALUES($id, $e, $u, $w)",
                    new { id, e = r.NewEpoch, u = x, w = r.WrappedKeys[people.NameOf(x)] }, tx);
            Db.Exec(c, "UPDATE conversations SET epoch = $e, sealed_title = COALESCE($t, sealed_title) WHERE id = $id", new { id, e = r.NewEpoch, t = r.SealedTitle }, tx);
            if (!after.Any(x => (Db.Scalar(c, "SELECT role FROM conversation_members WHERE conversation_id = $id AND user_id = $u", new { id, u = x }, tx) as string) == "owner"))
                Db.Exec(c, "UPDATE conversation_members SET role = 'owner' WHERE conversation_id = $id AND user_id = $u", new { id, u = after[0] }, tx);
            tx.Commit();
        }
        live.ToUsers(current.Union(add), LiveTypes.Conversation, new { conversationId = id });
        return current.Contains(me.UserId) && after.Contains(me.UserId) ? Summary(c, id, me.UserId)! : EmptySummary(id, kind);
    }

    /// <summary>Leaves a group or meeting chat. (Other members switch to a new key the next time anyone changes members.)</summary>
    public void Leave(SessionUser me, string id)
    {
        using var c = db.Open();
        RequireMember(c, id, me.UserId);
        var (kind, _) = KindAndEpoch(c, id);
        if (kind == ConversationKind.Direct) throw Bad("You can't leave a one-on-one chat. Block the person instead, or mute the chat.");
        var before = MemberIds(c, id);
        Db.Exec(c, "DELETE FROM conversation_members WHERE conversation_id = $id AND user_id = $me", new { id, me = me.UserId });
        var rest = MemberIds(c, id);
        if (rest.Count == 0) { DeleteConversation(c, id); }
        else if (!rest.Any(x => (Db.Scalar(c, "SELECT role FROM conversation_members WHERE conversation_id = $id AND user_id = $u", new { id, u = x }) as string) == "owner"))
            Db.Exec(c, "UPDATE conversation_members SET role = 'owner' WHERE conversation_id = $id AND user_id = $u", new { id, u = rest[0] });
        live.ToUsers(before, LiveTypes.Conversation, new { conversationId = id });
    }

    public ConversationSummary SetTitle(SessionUser me, string id, string? sealedTitle)
    {
        using var c = db.Open();
        RequireMember(c, id, me.UserId);
        if (KindAndEpoch(c, id).Kind == ConversationKind.Direct) throw Bad("One-on-one chats don't have a name.");
        if (sealedTitle != null) RequireSealed(sealedTitle, "sealedTitle");
        Db.Exec(c, "UPDATE conversations SET sealed_title = $t WHERE id = $id", new { id, t = sealedTitle });
        live.ToUsers(MemberIds(c, id), LiveTypes.Conversation, new { conversationId = id });
        return Summary(c, id, me.UserId)!;
    }

    public ConversationSummary Mute(SessionUser me, string id, bool muted)
    {
        using var c = db.Open();
        RequireMember(c, id, me.UserId);
        Db.Exec(c, "UPDATE conversation_members SET muted = $m WHERE conversation_id = $id AND user_id = $me", new { id, me = me.UserId, m = muted ? 1 : 0 });
        live.ToUser(me.UserId, LiveTypes.Conversation, new { conversationId = id });
        return Summary(c, id, me.UserId)!;
    }

    // ----- Messages -----

    public MessagesResponse Messages(SessionUser me, string id, long? after, long? before, int limit)
    {
        using var c = db.Open();
        long joined = RequireMember(c, id, me.UserId);
        limit = Math.Clamp(limit, 1, 500);
        List<MessageEnvelope> list;
        if (before != null)
        {
            list = Db.Query(c, $"SELECT {MessageColumns} FROM messages m WHERE conversation_id = $id AND seq > $joined AND seq < $before ORDER BY seq DESC LIMIT $n",
                r => Envelope(r, c), new { id, joined, before, n = limit + 1 });
        }
        else
        {
            list = Db.Query(c, $"SELECT {MessageColumns} FROM messages m WHERE conversation_id = $id AND seq > $joined AND seq > $after ORDER BY seq LIMIT $n",
                r => Envelope(r, c), new { id, joined, after = after ?? 0, n = limit + 1 });
        }
        bool more = list.Count > limit;
        if (more) list.RemoveAt(list.Count - 1);
        return new MessagesResponse(list, more);
    }

    private const string MessageColumns = "m.conversation_id, m.seq, m.id, (SELECT username FROM users WHERE id = m.sender_id), m.epoch, m.kind, m.payload, m.sent_at, m.edited_at, m.deleted";

    private static MessageEnvelope Envelope(SqliteDataReader r, SqliteConnection _) => new(r.GetString(0), r.GetInt64(1), r.GetString(2),
        r.IsDBNull(3) ? "" : r.GetString(3), r.GetInt32(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), Db.Date(r, 7)!.Value, Db.Date(r, 8), r.GetInt64(9) != 0);

    public SendMessageResponse Send(SessionUser me, string convId, SendMessageRequest r)
    {
        if (!IsId(r.Id)) throw Bad("Message ids are 32 lowercase hex characters.");
        RequireSealed(r.Payload, "payload", Protocol.MaxMessageChars);
        string kind = r.Kind ?? MessageKind.Message;
        if (!MessageKind.IsValid(kind)) throw Bad("Unknown message kind.");

        using var c = db.Open();
        RequireMember(c, convId, me.UserId);
        var (convKind, epoch) = KindAndEpoch(c, convId);
        if (r.Epoch != epoch) throw new ApiProblem(409, "stale_epoch", "This chat's key changed. Reload the chat and send again.");
        var members = MemberIds(c, convId);
        if (convKind == ConversationKind.Direct)
        {
            long them = members.FirstOrDefault(x => x != me.UserId);
            if (them == 0 || people.EitherBlocked(me.UserId, them)) throw new ApiProblem(403, "not_allowed", "You can't message this person.");
        }
        else if (kind == MessageKind.Voicemail) throw Bad("Voicemail is for one-on-one calls.");

        long seq;
        string now = Db.Now();
        using (var tx = c.BeginTransaction())
        {
            if (Db.Scalar(c, "SELECT 1 FROM messages WHERE id = $id", new { id = r.Id }, tx) != null)
                throw new ApiProblem(409, "exists", "That message was already sent.");
            seq = (long)Db.Scalar(c, "SELECT last_seq FROM conversations WHERE id = $id", new { id = convId }, tx)! + 1;
            Db.Exec(c, "INSERT INTO messages(conversation_id, seq, id, sender_id, epoch, kind, payload, sent_at) VALUES($c, $seq, $id, $me, $e, $k, $p, $now)",
                new { c = convId, seq, id = r.Id, me = me.UserId, e = r.Epoch, k = kind, p = r.Payload, now }, tx);
            Db.Exec(c, "UPDATE conversations SET last_seq = $seq, last_at = $now, last_sender_id = $me WHERE id = $id", new { id = convId, seq, now, me = me.UserId }, tx);
            Db.Exec(c, "UPDATE conversation_members SET read_seq = $seq WHERE conversation_id = $id AND user_id = $me", new { id = convId, seq, me = me.UserId }, tx);
            foreach (string blob in r.Blobs ?? [])
                if (Db.Exec(c, "UPDATE blobs SET message_id = $m WHERE id = $b AND conversation_id = $c AND uploader_id = $me", new { m = r.Id, b = blob, c = convId, me = me.UserId }, tx) == 0)
                    throw Bad($"File {blob} wasn't uploaded to this chat.");
            if (kind == MessageKind.Voicemail)
                foreach (long u in members.Where(x => x != me.UserId))
                    Db.Exec(c, "INSERT OR IGNORE INTO voicemail_state(message_id, user_id) VALUES($m, $u)", new { m = r.Id, u }, tx);
            tx.Commit();
        }
        var env = new MessageEnvelope(convId, seq, r.Id, me.Username, r.Epoch, kind, r.Payload, DateTime.Parse(now, null, System.Globalization.DateTimeStyles.RoundtripKind), null, false);
        live.ToUsers(members, LiveTypes.Message, new { message = env });
        if (kind == MessageKind.Voicemail) live.ToUsers(members.Where(x => x != me.UserId), LiveTypes.Voicemail, new { message = env });
        return new SendMessageResponse(seq, env.SentAt);
    }

    public void Edit(SessionUser me, string convId, string messageId, string payload)
    {
        RequireSealed(payload, "payload", Protocol.MaxMessageChars);
        using var c = db.Open();
        RequireMember(c, convId, me.UserId);
        if (Db.Exec(c, "UPDATE messages SET payload = $p, edited_at = $now WHERE conversation_id = $c AND id = $id AND sender_id = $me AND deleted = 0 AND kind = 'message'",
            new { p = payload, now = Db.Now(), c = convId, id = messageId, me = me.UserId }) == 0)
            throw new ApiProblem(404, "not_found", "You can only edit your own messages.");
        var env = Db.Query(c, $"SELECT {MessageColumns} FROM messages m WHERE id = $id", r => Envelope(r, c), new { id = messageId })[0];
        live.ToUsers(MemberIds(c, convId), LiveTypes.MessageEdited, new { message = env });
    }

    /// <summary>Deletes your own message (for everyone) and any files shared with it.</summary>
    public void Delete(SessionUser me, string convId, string messageId)
    {
        using var c = db.Open();
        RequireMember(c, convId, me.UserId);
        if (Db.Exec(c, "UPDATE messages SET payload = NULL, deleted = 1, edited_at = $now WHERE conversation_id = $c AND id = $id AND sender_id = $me AND deleted = 0",
            new { now = Db.Now(), c = convId, id = messageId, me = me.UserId }) == 0)
            throw new ApiProblem(404, "not_found", "You can only delete your own messages.");
        foreach (string blob in Db.Query(c, "SELECT id FROM blobs WHERE message_id = $id", r => r.GetString(0), new { id = messageId }))
            DeleteBlob(c, blob);
        live.ToUsers(MemberIds(c, convId), LiveTypes.MessageDeleted, new { conversationId = convId, id = messageId });
    }

    public void MarkRead(SessionUser me, string convId, long seq)
    {
        using var c = db.Open();
        RequireMember(c, convId, me.UserId);
        long last = (long)Db.Scalar(c, "SELECT last_seq FROM conversations WHERE id = $id", new { id = convId })!;
        seq = Math.Min(seq, last);
        if (Db.Exec(c, "UPDATE conversation_members SET read_seq = $seq WHERE conversation_id = $id AND user_id = $me AND read_seq < $seq",
            new { id = convId, me = me.UserId, seq }) == 0) return;
        // Read receipts go to everyone only if this person shares them; their own devices always hear about it.
        var to = people.ReadReceiptsOn(me.UserId) ? MemberIds(c, convId) : [me.UserId];
        live.ToUsers(to, LiveTypes.Read, new { conversationId = convId, username = me.Username, seq });
    }

    public void Typing(SessionUser me, string convId)
    {
        if (!IsId(convId)) return;
        using var c = db.Open();
        if (Db.Scalar(c, "SELECT 1 FROM conversation_members WHERE conversation_id = $id AND user_id = $me", new { id = convId, me = me.UserId }) == null) return;
        live.ToUsers(MemberIds(c, convId).Where(x => x != me.UserId), LiveTypes.Typing, new { conversationId = convId, username = me.Username });
    }

    // ----- Files -----

    public async Task<BlobResponse> SaveBlob(SessionUser me, string convId, string blobId, Stream body, CancellationToken ct)
    {
        if (!IsId(blobId)) throw Bad("File ids are 32 lowercase hex characters.");
        using (var c = db.Open())
        {
            RequireMember(c, convId, me.UserId);
            if (Db.Scalar(c, "SELECT 1 FROM blobs WHERE id = $id", new { id = blobId }) != null) throw new ApiProblem(409, "exists", "That file is already uploaded.");
        }
        Directory.CreateDirectory(BlobFolder);
        string path = Path.Combine(BlobFolder, blobId), temp = path + ".part";
        long size = 0;
        try
        {
            await using (var file = File.Create(temp))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(buffer, ct)) > 0)
                {
                    size += n;
                    if (size > Protocol.MaxBlobBytes) throw new ApiProblem(413, "too_big", $"Files can be up to {Protocol.MaxBlobBytes / 1024 / 1024} MB.");
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            if (size < 28) throw Bad("That isn't a sealed file.");
            File.Move(temp, path, true);
        }
        finally { try { File.Delete(temp); } catch { } }
        using (var c = db.Open())
            Db.Exec(c, "INSERT INTO blobs(id, conversation_id, uploader_id, size, created_at) VALUES($id, $c, $me, $size, $now)",
                new { id = blobId, c = convId, me = me.UserId, size, now = Db.Now() });
        return new BlobResponse(blobId, size);
    }

    public string BlobPath(SessionUser me, string blobId)
    {
        if (!IsId(blobId)) throw new ApiProblem(404, "not_found", "No such file.");
        using var c = db.Open();
        string? conv = Db.Scalar(c, "SELECT conversation_id FROM blobs WHERE id = $id", new { id = blobId }) as string;
        string path = Path.Combine(BlobFolder, blobId);
        if (conv == null || !File.Exists(path) || Db.Scalar(c, "SELECT 1 FROM conversation_members WHERE conversation_id = $c AND user_id = $me", new { c = conv, me = me.UserId }) == null)
            throw new ApiProblem(404, "not_found", "No such file.");
        return path;
    }

    private void DeleteBlob(SqliteConnection c, string blobId)
    {
        Db.Exec(c, "DELETE FROM blobs WHERE id = $id", new { id = blobId });
        try { File.Delete(Path.Combine(BlobFolder, blobId)); } catch { }
    }

    /// <summary>Uploads nobody sent within a day (a closed app, a canceled send) are cleaned up.</summary>
    public int CleanOrphanBlobs()
    {
        using var c = db.Open();
        var old = Db.Query(c, "SELECT id FROM blobs WHERE message_id IS NULL AND created_at < $cutoff", r => r.GetString(0),
            new { cutoff = DateTime.UtcNow.AddDays(-1).ToString("O") });
        foreach (var id in old) DeleteBlob(c, id);
        return old.Count;
    }

    private void DeleteConversation(SqliteConnection c, string id)
    {
        foreach (var blob in Db.Query(c, "SELECT id FROM blobs WHERE conversation_id = $id", r => r.GetString(0), new { id }))
            try { File.Delete(Path.Combine(BlobFolder, blob)); } catch { }
        Db.Exec(c, "DELETE FROM conversations WHERE id = $id", new { id });
    }

    // ----- Voicemail -----

    public VoicemailResponse Voicemail(SessionUser me)
    {
        using var c = db.Open();
        var list = Db.Query(c, $"""
            SELECT {MessageColumns}, v.heard FROM messages m
            JOIN voicemail_state v ON v.message_id = m.id AND v.user_id = $me
            JOIN conversation_members cm ON cm.conversation_id = m.conversation_id AND cm.user_id = $me
            WHERE m.kind = 'voicemail' AND m.deleted = 0 AND v.hidden = 0
            ORDER BY m.sent_at DESC LIMIT 500
            """, r => new VoicemailEntry(Envelope(r, c), r.GetInt64(10) != 0), new { me = me.UserId });
        return new VoicemailResponse(list);
    }

    public void SetHeard(SessionUser me, string messageId, bool heard)
    {
        using var c = db.Open();
        if (Db.Exec(c, "UPDATE voicemail_state SET heard = $h WHERE message_id = $m AND user_id = $me", new { h = heard ? 1 : 0, m = messageId, me = me.UserId }) == 0)
            throw new ApiProblem(404, "not_found", "No such voicemail.");
        live.ToUser(me.UserId, LiveTypes.Voicemail, new { id = messageId, heard });
    }

    public void HideVoicemail(SessionUser me, string messageId)
    {
        using var c = db.Open();
        if (Db.Exec(c, "UPDATE voicemail_state SET hidden = 1, heard = 1 WHERE message_id = $m AND user_id = $me", new { m = messageId, me = me.UserId }) == 0)
            throw new ApiProblem(404, "not_found", "No such voicemail.");
        live.ToUser(me.UserId, LiveTypes.Voicemail, new { id = messageId, deleted = true });
    }

    // ----- Helpers -----

    /// <summary>Throws unless the user is in the conversation; returns the seq they joined at (they can't read earlier messages).</summary>
    public long RequireMember(SqliteConnection c, string convId, long userId)
    {
        if (!IsId(convId)) throw new ApiProblem(404, "not_found", "No such conversation.");
        return Db.Scalar(c, "SELECT joined_seq FROM conversation_members WHERE conversation_id = $id AND user_id = $u", new { id = convId, u = userId }) as long?
            ?? throw new ApiProblem(404, "not_found", "No such conversation.");
    }

    public bool IsMember(string convId, long userId)
    {
        if (!IsId(convId)) return false;
        using var c = db.Open();
        return Db.Scalar(c, "SELECT 1 FROM conversation_members WHERE conversation_id = $id AND user_id = $u", new { id = convId, u = userId }) != null;
    }

    public List<long> MemberIds(string convId)
    {
        using var c = db.Open();
        return MemberIds(c, convId);
    }

    public static List<long> MemberIds(SqliteConnection c, string convId) =>
        Db.Query(c, "SELECT user_id FROM conversation_members WHERE conversation_id = $id", r => r.GetInt64(0), new { id = convId });

    public (string Kind, int Epoch) KindAndEpoch(string convId)
    {
        using var c = db.Open();
        return KindAndEpoch(c, convId);
    }

    private static (string Kind, int Epoch) KindAndEpoch(SqliteConnection c, string convId)
    {
        var rows = Db.Query(c, "SELECT kind, epoch FROM conversations WHERE id = $id", r => (Kind: r.GetString(0), Epoch: r.GetInt32(1)), new { id = convId });
        if (rows.Count == 0) throw new ApiProblem(404, "not_found", "No such conversation.");
        return rows[0];
    }

    private static ConversationSummary EmptySummary(string id, string kind) =>
        new(id, kind, null, 0, null, [], 0, null, null, 0, 0, false, DateTime.UtcNow);

    private static void CheckKeys(Dictionary<string, string>? keys, List<string> members)
    {
        if (keys == null || keys.Count != members.Count || members.Any(m => !keys.TryGetValue(m, out var w) || !w.StartsWith("b1.") || w.Length > 2000))
            throw Bad("wrappedKeys must have the conversation key boxed for every member (and nobody else).");
    }

    private static void RequireSealed(string? value, string field, int max = 10_000)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith("v1.") || value.Length > max) throw Bad($"Missing or invalid {field}.");
    }

    public static bool IsId(string? id) => id is { Length: 32 } && id.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static ApiProblem Bad(string message) => new(400, "bad_request", message);
}
