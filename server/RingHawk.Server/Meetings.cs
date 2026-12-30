using RingHawk.Core;

namespace RingHawk.Server;

/// <summary>
/// Meetings: a group video call planned for a time, with its own chat (a "meeting" conversation, made by the app
/// with its key boxed for everyone invited) and a short code like "7KQ4-M2XD-9PRT" to find it again. The meeting's
/// name is sealed in the conversation, so the server doesn't know it. Starting the meeting's call doesn't ring
/// anyone; invited people see "Join" in their app.
/// </summary>
public sealed class Meetings(Db db, LiveHub live, Chats chats, Calls calls)
{
    public MeetingInfo Create(SessionUser me, CreateMeetingRequest r)
    {
        if (!chats.IsMember(r.ConversationId, me.UserId)) throw new ApiProblem(404, "not_found", "No such conversation.");
        if (chats.KindAndEpoch(r.ConversationId).Kind != ConversationKind.Meeting) throw new ApiProblem(400, "bad_request", "Meetings need a meeting chat.");
        if (r.DurationMinutes is < 5 or > 24 * 60) throw new ApiProblem(400, "bad_request", "Meetings last 5 minutes to 24 hours.");
        string id = E2E.NewId(), code = Secrets.NewInviteCode();
        using (var c = db.Open())
        {
            if (Db.Scalar(c, "SELECT 1 FROM meetings WHERE conversation_id = $c", new { c = r.ConversationId }) != null)
                throw new ApiProblem(409, "exists", "This chat already has a meeting.");
            Db.Exec(c, "INSERT INTO meetings(id, code, conversation_id, host_id, starts_at, duration_minutes, created_at) VALUES($id, $code, $c, $me, $at, $d, $now)",
                new { id, code, c = r.ConversationId, me = me.UserId, at = r.StartsAt.ToUniversalTime().ToString("O"), d = r.DurationMinutes, now = Db.Now() });
        }
        var info = Get(id)!;
        live.ToUsers(chats.MemberIds(r.ConversationId), LiveTypes.Meeting, new { meeting = info });
        return info;
    }

    /// <summary>Your meetings: upcoming ones, ones in progress, and ones from the last week.</summary>
    public MeetingsResponse List(SessionUser me)
    {
        using var c = db.Open();
        var ids = Db.Query(c, """
            SELECT mt.id FROM meetings mt JOIN conversation_members m ON m.conversation_id = mt.conversation_id AND m.user_id = $me
            WHERE mt.starts_at > $since ORDER BY mt.starts_at
            """, r => r.GetString(0), new { me = me.UserId, since = DateTime.UtcNow.AddDays(-7).ToString("O") });
        return new MeetingsResponse(ids.Select(id => Get(id)!).ToList());
    }

    public MeetingInfo Update(SessionUser me, string id, UpdateMeetingRequest r)
    {
        var m = Get(id) ?? throw NotFound();
        if (!chats.IsMember(m.ConversationId, me.UserId)) throw NotFound();
        using (var c = db.Open())
        {
            long? host = Db.Scalar(c, "SELECT host_id FROM meetings WHERE id = $id", new { id }) as long?;
            if (host != me.UserId) throw new ApiProblem(403, "not_allowed", "Only the person who set up the meeting can change it.");
            if (r.DurationMinutes is int d && d is < 5 or > 24 * 60) throw new ApiProblem(400, "bad_request", "Meetings last 5 minutes to 24 hours.");
            Db.Exec(c, """
                UPDATE meetings SET starts_at = COALESCE($at, starts_at), duration_minutes = COALESCE($d, duration_minutes), canceled = COALESCE($x, canceled)
                WHERE id = $id
                """, new { id, at = r.StartsAt?.ToUniversalTime().ToString("O"), d = r.DurationMinutes, x = r.Canceled is bool b ? (b ? 1 : 0) : (int?)null });
        }
        var info = Get(id)!;
        live.ToUsers(chats.MemberIds(m.ConversationId), LiveTypes.Meeting, new { meeting = info });
        return info;
    }

    public MeetingInfo ByCode(SessionUser me, string code)
    {
        using var c = db.Open();
        string? id = Db.Scalar(c, "SELECT id FROM meetings WHERE code = $code", new { code = code.Trim().ToUpperInvariant() }) as string;
        var m = id == null ? null : Get(id);
        if (m == null || !chats.IsMember(m.ConversationId, me.UserId)) throw NotFound();
        return m;
    }

    public MeetingInfo? Get(string id)
    {
        using var c = db.Open();
        var rows = Db.Query(c, """
            SELECT mt.id, mt.code, mt.conversation_id, cv.sealed_title, (SELECT username FROM users WHERE id = mt.host_id), mt.starts_at, mt.duration_minutes,
                   mt.canceled, mt.created_at
            FROM meetings mt JOIN conversations cv ON cv.id = mt.conversation_id WHERE mt.id = $id
            """, r => new MeetingInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? "" : r.GetString(4),
                Db.Date(r, 5)!.Value, r.GetInt32(6), r.GetInt64(7) != 0, null, Db.Date(r, 8)!.Value), new { id });
        if (rows.Count == 0) return null;
        return rows[0] with { ActiveCallId = calls.ActiveFor(rows[0].ConversationId) };
    }

    private static ApiProblem NotFound() => new(404, "not_found", "No such meeting.");
}
