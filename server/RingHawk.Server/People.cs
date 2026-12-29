using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using RingHawk.Core;

namespace RingHawk.Server;

/// <summary>Profiles, presence (available / away / busy / offline) and contacts with friend requests and blocking.</summary>
public sealed class People(Db db, LiveHub live, IServiceProvider services)
{
    private Calls Calls => services.GetRequiredService<Calls>();
    private readonly ConcurrentDictionary<long, string> _lastPresence = new();

    // ----- Profile -----

    public ProfileResponse Profile(SessionUser me)
    {
        using var c = db.Open();
        return Db.Query(c, """
            SELECT username, COALESCE(display_name, username), status_message, status, avatar IS NOT NULL, who_can_call, read_receipts, discoverable, identity_public
            FROM users WHERE id = $id
            """, r => new ProfileResponse(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetInt64(4) != 0,
                new PrivacySettings(r.GetString(5), r.GetInt64(6) != 0, r.GetInt64(7) != 0), r.IsDBNull(8) ? "" : r.GetString(8)), new { id = me.UserId })[0];
    }

    public ProfileResponse UpdateProfile(SessionUser me, ProfileRequest r)
    {
        using (var c = db.Open())
        {
            if (r.DisplayName != null)
                Db.Exec(c, "UPDATE users SET display_name = $n WHERE id = $id", new { n = Accounts.CleanDisplayName(r.DisplayName) ?? me.Username, id = me.UserId });
            if (r.StatusMessage != null)
                Db.Exec(c, "UPDATE users SET status_message = $m WHERE id = $id", new { m = CleanStatus(r.StatusMessage), id = me.UserId });
        }
        PresenceMaybeChanged(me.UserId, force: true);
        return Profile(me);
    }

    public ProfileResponse SetStatus(SessionUser me, StatusRequest r)
    {
        if (!Presence.IsSettable(r.Status)) throw new ApiProblem(400, "bad_request", "Status is available, away, busy or invisible.");
        using (var c = db.Open())
        {
            Db.Exec(c, "UPDATE users SET status = $s WHERE id = $id", new { s = r.Status, id = me.UserId });
            if (r.StatusMessage != null)
                Db.Exec(c, "UPDATE users SET status_message = $m WHERE id = $id", new { m = CleanStatus(r.StatusMessage), id = me.UserId });
        }
        PresenceMaybeChanged(me.UserId, force: true);
        return Profile(me);
    }

    public ProfileResponse SetPrivacy(SessionUser me, PrivacySettings p)
    {
        if (p.WhoCanCall is not (PrivacySettings.ContactsOnly or PrivacySettings.Everyone))
            throw new ApiProblem(400, "bad_request", "whoCanCall is \"contacts\" or \"everyone\".");
        using var c = db.Open();
        Db.Exec(c, "UPDATE users SET who_can_call = $w, read_receipts = $r, discoverable = $d WHERE id = $id",
            new { w = p.WhoCanCall, r = p.ReadReceipts ? 1 : 0, d = p.Discoverable ? 1 : 0, id = me.UserId });
        return Profile(me);
    }

    public void SetAvatar(SessionUser me, byte[]? png)
    {
        if (png != null && (png.Length > 512 * 1024 || png.Length < 8 || png[0] != 0x89 || png[1] != (byte)'P'))
            throw new ApiProblem(400, "bad_request", "Pictures are PNG files up to 512 KB.");
        using (var c = db.Open())
            Db.Exec(c, "UPDATE users SET avatar = $a WHERE id = $id", new { a = (object?)png ?? DBNull.Value, id = me.UserId });
        PresenceMaybeChanged(me.UserId, force: true);
    }

    public byte[]? Avatar(SessionUser viewer, string username)
    {
        long id = IdOf(username) ?? throw NotFound();
        if (IsBlockedBy(viewer.UserId, id)) throw NotFound();
        using var c = db.Open();
        return Db.Scalar(c, "SELECT avatar FROM users WHERE id = $id", new { id }) as byte[];
    }

    private static string? CleanStatus(string s)
    {
        string t = new string(s.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > 140 ? t[..140] : t;
    }

    // ----- Presence -----

    /// <summary>What others see: offline when no device is connected (or they chose invisible), busy in a call.</summary>
    public string PresenceOf(long userId, string? setStatus = null)
    {
        if (!live.IsOnline(userId)) return Presence.Offline;
        setStatus ??= StatusOf(userId);
        if (setStatus == Presence.Invisible) return Presence.Offline;
        if (setStatus == Presence.Busy || Calls.IsInCall(userId)) return Presence.Busy;
        if (setStatus == Presence.Away || !live.IsActive(userId)) return Presence.Away;
        return Presence.Available;
    }

    private string StatusOf(long userId)
    {
        using var c = db.Open();
        return Db.Scalar(c, "SELECT status FROM users WHERE id = $id", new { id = userId }) as string ?? Presence.Available;
    }

    /// <summary>Tells contacts and chat partners when someone's presence (or profile) changes.</summary>
    public void PresenceMaybeChanged(long userId, bool force = false)
    {
        string now = PresenceOf(userId);
        string? before = _lastPresence.TryGetValue(userId, out var b) ? b : null;
        _lastPresence[userId] = now;
        if (!force && before == now) return;
        if (now == Presence.Offline)
        {
            using var c = db.Open();
            Db.Exec(c, "UPDATE users SET last_seen_at = $now WHERE id = $id", new { now = Db.Now(), id = userId });
        }
        var watchers = Watchers(userId);
        if (watchers.Count == 0) return;
        foreach (var w in watchers)
        {
            var card = Card(userId, w);
            if (card != null) live.ToUser(w, LiveTypes.PresenceChanged, new { user = card });
        }
        // Their own other devices see it too (status picker)
        var self = Card(userId, userId);
        if (self != null) live.ToUser(userId, LiveTypes.PresenceChanged, new { user = self });
    }

    /// <summary>People who see this person's presence: accepted contacts and anyone they share a chat with.</summary>
    public List<long> Watchers(long userId)
    {
        using var c = db.Open();
        return Db.Query(c, """
            SELECT contact_id FROM contacts WHERE user_id = $u AND state = 'accepted'
            UNION
            SELECT DISTINCT m2.user_id FROM conversation_members m1 JOIN conversation_members m2 ON m2.conversation_id = m1.conversation_id
            WHERE m1.user_id = $u AND m2.user_id <> $u
            """, r => r.GetInt64(0), new { u = userId })
            .Where(id => !IsBlockedBy(id, userId) && !IsBlockedBy(userId, id)).ToList();
    }

    // ----- Cards and search -----

    public UserCard? Card(long userId, long viewerId)
    {
        using var c = db.Open();
        return Card(c, userId, viewerId);
    }

    public UserCard? Card(SqliteConnection c, long userId, long viewerId)
    {
        var row = Db.Query(c, """
            SELECT username, COALESCE(display_name, username), identity_public, status, status_message, avatar IS NOT NULL, last_seen_at, disabled
            FROM users WHERE id = $id
            """, r => (Name: r.GetString(0), Display: r.GetString(1), Key: r.IsDBNull(2) ? "" : r.GetString(2), Status: r.GetString(3),
                Message: r.IsDBNull(4) ? null : r.GetString(4), Avatar: r.GetInt64(5) != 0, Seen: Db.Date(r, 6), Disabled: r.GetInt64(7) != 0), new { id = userId });
        if (row.Count == 0) return null;
        var u = row[0];
        bool blocked = viewerId != userId && IsBlockedBy(viewerId, userId, c);
        string presence = blocked || u.Disabled ? Presence.Offline : PresenceOf(userId, u.Status);
        bool hideSeen = blocked || (u.Status == Presence.Invisible && viewerId != userId);
        return new UserCard(u.Name, u.Display, u.Key, presence, blocked ? null : u.Message, !blocked && u.Avatar, hideSeen ? null : u.Seen);
    }

    public UserCard UserByName(SessionUser viewer, string username)
    {
        long id = IdOf(username) ?? throw NotFound();
        if (IsBlockedBy(viewer.UserId, id)) throw NotFound();
        return Card(id, viewer.UserId) ?? throw NotFound();
    }

    /// <summary>
    /// Finds people to add: an exact username always matches (unless they blocked you); otherwise only people who allow
    /// being found, by the start of their username or any part of their display name. Up to 20.
    /// </summary>
    public UserSearchResponse Search(SessionUser viewer, string? query)
    {
        string q = (query ?? "").Trim().ToLowerInvariant();
        if (q.Length < 2) return new UserSearchResponse([]);
        using var c = db.Open();
        var ids = Db.Query(c, """
            SELECT id FROM users
            WHERE id <> $me AND disabled = 0 AND (username = $q OR (discoverable = 1 AND (username LIKE $prefix ESCAPE '\' OR LOWER(COALESCE(display_name, '')) LIKE $any ESCAPE '\')))
            ORDER BY (username = $q) DESC, username LIMIT 20
            """, r => r.GetInt64(0), new { me = viewer.UserId, q, prefix = Like(q) + "%", any = "%" + Like(q) + "%" });
        return new UserSearchResponse(ids.Where(id => !IsBlockedBy(viewer.UserId, id, c)).Select(id => Card(c, id, viewer.UserId)!).ToList());
    }

    private static string Like(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    // ----- Contacts -----

    public List<ContactEntry> Contacts(SessionUser me)
    {
        using var c = db.Open();
        var rows = Db.Query(c, "SELECT contact_id, state, since, favorite FROM contacts WHERE user_id = $me",
            r => (Id: r.GetInt64(0), State: r.GetString(1), Since: Db.Date(r, 2)!.Value, Fav: r.GetInt64(3) != 0), new { me = me.UserId });
        return rows.Select(x => Card(c, x.Id, me.UserId) is { } card ? new ContactEntry(card, x.State, x.Since, x.Fav) : null)
            .Where(e => e != null).Select(e => e!)
            .OrderByDescending(e => e.Favorite).ThenBy(e => e.User.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Sends a contact request (or accepts theirs, if they already asked).</summary>
    public ContactEntry Add(SessionUser me, string username)
    {
        long them = IdOf(username) ?? throw NotFound("There's no one called that on this server.");
        if (them == me.UserId) throw new ApiProblem(400, "bad_request", "That's you.");
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        string? mine = State(c, me.UserId, them, tx), theirs = State(c, them, me.UserId, tx);
        if (mine == ContactState.Blocked) throw new ApiProblem(409, "blocked", "You blocked this person. Unblock them first.");
        if (theirs == ContactState.Blocked) throw new ApiProblem(403, "cant_add", "Your request couldn't be sent.");
        if (mine == ContactState.Accepted) { tx.Commit(); return Entry(me.UserId, them); }
        if (theirs == ContactState.Outgoing)
        {
            Set(c, me.UserId, them, ContactState.Accepted, tx);
            Set(c, them, me.UserId, ContactState.Accepted, tx);
        }
        else
        {
            Set(c, me.UserId, them, ContactState.Outgoing, tx);
            Set(c, them, me.UserId, ContactState.Incoming, tx);
        }
        tx.Commit();
        Notify(me.UserId, them);
        return Entry(me.UserId, them);
    }

    public ContactEntry Accept(SessionUser me, string username)
    {
        long them = IdOf(username) ?? throw NotFound();
        using (var c = db.Open())
        using (var tx = c.BeginTransaction())
        {
            if (State(c, me.UserId, them, tx) != ContactState.Incoming) throw NotFound("There's no request from that person.");
            Set(c, me.UserId, them, ContactState.Accepted, tx);
            Set(c, them, me.UserId, ContactState.Accepted, tx);
            tx.Commit();
        }
        Notify(me.UserId, them);
        return Entry(me.UserId, them);
    }

    /// <summary>Declines a request, cancels one you sent, or removes a contact (for both people). Blocks stay.</summary>
    public void Remove(SessionUser me, string username)
    {
        long them = IdOf(username) ?? throw NotFound();
        using (var c = db.Open())
        using (var tx = c.BeginTransaction())
        {
            if (State(c, me.UserId, them, tx) is null or ContactState.Blocked) throw NotFound("That person isn't in your contacts.");
            Db.Exec(c, "DELETE FROM contacts WHERE user_id = $me AND contact_id = $them", new { me = me.UserId, them }, tx);
            if (State(c, them, me.UserId, tx) != ContactState.Blocked)
                Db.Exec(c, "DELETE FROM contacts WHERE user_id = $them AND contact_id = $me", new { me = me.UserId, them }, tx);
            tx.Commit();
        }
        live.ToUser(me.UserId, LiveTypes.Contact, new { username = NameOf(them), removed = true });
        live.ToUser(them, LiveTypes.Contact, new { username = me.Username, removed = true });
    }

    /// <summary>Blocks someone: they can't message, call or add you, and they stop seeing your presence.</summary>
    public ContactEntry Block(SessionUser me, string username)
    {
        long them = IdOf(username) ?? throw NotFound();
        if (them == me.UserId) throw new ApiProblem(400, "bad_request", "That's you.");
        using (var c = db.Open())
        using (var tx = c.BeginTransaction())
        {
            Set(c, me.UserId, them, ContactState.Blocked, tx);
            if (State(c, them, me.UserId, tx) != ContactState.Blocked)
                Db.Exec(c, "DELETE FROM contacts WHERE user_id = $them AND contact_id = $me", new { me = me.UserId, them }, tx);
            tx.Commit();
        }
        live.ToUser(them, LiveTypes.Contact, new { username = me.Username, removed = true });
        Notify(me.UserId, them, onlyMe: true);
        return Entry(me.UserId, them);
    }

    public void Unblock(SessionUser me, string username)
    {
        long them = IdOf(username) ?? throw NotFound();
        using (var c = db.Open())
            Db.Exec(c, "DELETE FROM contacts WHERE user_id = $me AND contact_id = $them AND state = 'blocked'", new { me = me.UserId, them });
        live.ToUser(me.UserId, LiveTypes.Contact, new { username = NameOf(them), removed = true });
    }

    public ContactEntry SetFavorite(SessionUser me, string username, bool favorite)
    {
        long them = IdOf(username) ?? throw NotFound();
        using (var c = db.Open())
            if (Db.Exec(c, "UPDATE contacts SET favorite = $f WHERE user_id = $me AND contact_id = $them AND state = 'accepted'",
                new { f = favorite ? 1 : 0, me = me.UserId, them }) == 0)
                throw NotFound("Only contacts can be favorites.");
        Notify(me.UserId, them, onlyMe: true);
        return Entry(me.UserId, them);
    }

    private ContactEntry Entry(long me, long them)
    {
        using var c = db.Open();
        var row = Db.Query(c, "SELECT state, since, favorite FROM contacts WHERE user_id = $me AND contact_id = $them",
            r => (State: r.GetString(0), Since: Db.Date(r, 1)!.Value, Fav: r.GetInt64(2) != 0), new { me, them });
        var card = Card(c, them, me)!;
        return row.Count == 0 ? new ContactEntry(card, "none", DateTime.UtcNow, false) : new ContactEntry(card, row[0].State, row[0].Since, row[0].Fav);
    }

    private void Notify(long a, long b, bool onlyMe = false)
    {
        live.ToUser(a, LiveTypes.Contact, new { contact = Entry(a, b) });
        if (!onlyMe) live.ToUser(b, LiveTypes.Contact, new { contact = Entry(b, a) });
    }

    private static string? State(SqliteConnection c, long user, long contact, SqliteTransaction? tx = null) =>
        Db.Scalar(c, "SELECT state FROM contacts WHERE user_id = $user AND contact_id = $contact", new { user, contact }, tx) as string;

    private static void Set(SqliteConnection c, long user, long contact, string state, SqliteTransaction tx) =>
        Db.Exec(c, """
            INSERT INTO contacts(user_id, contact_id, state, since) VALUES($user, $contact, $state, $now)
            ON CONFLICT(user_id, contact_id) DO UPDATE SET state = excluded.state, since = excluded.since,
                favorite = CASE WHEN excluded.state = 'accepted' THEN favorite ELSE 0 END
            """, new { user, contact, state, now = Db.Now() }, tx);

    // ----- Rules -----

    public bool AreContacts(long a, long b)
    {
        using var c = db.Open();
        return State(c, a, b) == ContactState.Accepted;
    }

    /// <summary>True when <paramref name="blocker"/> has blocked <paramref name="other"/>.</summary>
    public bool IsBlockedBy(long other, long blocker, SqliteConnection? conn = null)
    {
        if (conn != null) return State(conn, blocker, other) == ContactState.Blocked;
        using var c = db.Open();
        return State(c, blocker, other) == ContactState.Blocked;
    }

    public bool EitherBlocked(long a, long b) => IsBlockedBy(a, b) || IsBlockedBy(b, a);

    /// <summary>Whether <paramref name="from"/> may start a chat or call with <paramref name="to"/>: no blocks, and contacts unless "everyone" is allowed.</summary>
    public bool CanReach(long from, long to)
    {
        if (from == to || EitherBlocked(from, to)) return false;
        if (AreContacts(from, to)) return true;
        using var c = db.Open();
        return Db.Scalar(c, "SELECT who_can_call FROM users WHERE id = $to AND disabled = 0", new { to }) as string == PrivacySettings.Everyone;
    }

    public long? IdOf(string username)
    {
        string? name = Protocol.NormalizeUsername(username);
        if (name == null) return null;
        using var c = db.Open();
        return Db.Scalar(c, "SELECT id FROM users WHERE username = $name", new { name }) as long?;
    }

    public string NameOf(long id)
    {
        using var c = db.Open();
        return Db.Scalar(c, "SELECT username FROM users WHERE id = $id", new { id }) as string ?? "";
    }

    public bool ReadReceiptsOn(long userId)
    {
        using var c = db.Open();
        return Db.Scalar(c, "SELECT read_receipts FROM users WHERE id = $id", new { id = userId }) as long? != 0;
    }

    private static ApiProblem NotFound(string message = "There's no one by that name.") => new(404, "not_found", message);
}
