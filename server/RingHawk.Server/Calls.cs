using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using RingHawk.Core;

namespace RingHawk.Server;

/// <summary>
/// Voice and video calls. The server rings everyone's devices, keeps track of who's in the call and passes WebRTC
/// connection details (offers, answers, ICE candidates) between participants over the live connection. The audio
/// and video go straight between the devices (or through a TURN relay, if one is set up), encrypted by WebRTC.
/// Calls in progress live in memory; the call history is in the database.
/// </summary>
public sealed class Calls
{
    /// <summary>How long a call rings before it counts as missed (tests shorten it).</summary>
    public static TimeSpan RingTime { get; set; } = TimeSpan.FromSeconds(45);

    private sealed record Participant(long UserId, string Username, DateTime JoinedAt);

    private sealed class ActiveCall
    {
        public required string Id { get; init; }
        public required string ConversationId { get; init; }
        public required bool Video { get; init; }
        public required long StartedBy { get; init; }
        public required string StartedByName { get; init; }
        public string? MeetingId;
        public string Status = CallStatus.Ringing;
        public DateTime StartedAt = DateTime.UtcNow;
        public DateTime? AnsweredAt;
        public required List<long> Members { get; init; }
        public readonly Dictionary<string, Participant> Participants = [];
        public readonly HashSet<long> Declined = [];
        public readonly HashSet<long> EverJoined = [];
    }

    private readonly ConcurrentDictionary<string, ActiveCall> _active = new();
    private readonly Db _db;
    private readonly LiveHub _live;
    private readonly People _people;
    private readonly Chats _chats;
    private readonly SettingsStore _settings;
    private readonly ILogger<Calls> _log;
    public long CallsStarted;

    public Calls(Db db, LiveHub live, People people, Chats chats, SettingsStore settings, ILogger<Calls> log)
    {
        (_db, _live, _people, _chats, _settings, _log) = (db, live, people, chats, settings, log);
        // Calls that were going when the server last stopped are over.
        using var c = db.Open();
        Db.Exec(c, "UPDATE calls SET status = CASE WHEN status = 'ringing' THEN 'missed' ELSE 'ended' END, ended_at = COALESCE(ended_at, $now) WHERE status IN ('ringing', 'active')",
            new { now = Db.Now() });
    }

    public int ActiveCount => _active.Values.Count(a => a.Status is CallStatus.Ringing or CallStatus.Active);
    public int PeopleInCalls => _active.Values.Sum(a => a.Participants.Count);

    public bool IsInCall(long userId) => _active.Values.Any(a => a.Participants.Values.Any(p => p.UserId == userId));

    public string? ActiveFor(string conversationId) =>
        _active.Values.FirstOrDefault(a => a.ConversationId == conversationId && a.Status is CallStatus.Ringing or CallStatus.Active)?.Id;

    public List<IceServer> IceServers()
    {
        var list = new List<IceServer>();
        var stun = Lines(_settings.StunServers);
        if (stun.Count > 0) list.Add(new IceServer(stun));
        var turn = Lines(_settings.TurnServers);
        if (turn.Count > 0) list.Add(new IceServer(turn, _settings.TurnUsername, _settings.TurnPassword));
        return list;
    }

    private static List<string> Lines(string? s) =>
        (s ?? "").Split(['\n', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(u => u.StartsWith("stun:") || u.StartsWith("turn:") || u.StartsWith("turns:")).ToList();

    // ----- Starting, answering, leaving -----

    public JoinCallResponse Start(SessionUser me, StartCallRequest r)
    {
        if (!_chats.IsMember(r.ConversationId, me.UserId)) throw new ApiProblem(404, "not_found", "No such conversation.");
        if (ActiveFor(r.ConversationId) is string existing) return Join(me, existing);

        var (kind, _) = _chats.KindAndEpoch(r.ConversationId);
        var members = _chats.MemberIds(r.ConversationId);
        if (kind == ConversationKind.Direct)
        {
            long them = members.FirstOrDefault(x => x != me.UserId);
            if (them == 0 || !_people.CanReach(me.UserId, them))
                throw new ApiProblem(403, "not_allowed", "You can't call this person. They may only take calls from their contacts.");
        }
        if (r.MeetingId != null)
        {
            using var c = _db.Open();
            if (Db.Scalar(c, "SELECT conversation_id FROM meetings WHERE id = $id AND canceled = 0", new { id = r.MeetingId }) as string != r.ConversationId)
                throw new ApiProblem(404, "not_found", "No such meeting.");
        }

        var call = new ActiveCall
        {
            Id = E2E.NewId(), ConversationId = r.ConversationId, Video = r.Video, StartedBy = me.UserId, StartedByName = me.Username,
            MeetingId = r.MeetingId, Members = members,
        };
        // Meetings don't ring: people join from the meeting.
        if (r.MeetingId != null) { call.Status = CallStatus.Active; call.AnsweredAt = call.StartedAt; }
        call.Participants[me.SessionId] = new Participant(me.UserId, me.Username, DateTime.UtcNow);
        call.EverJoined.Add(me.UserId);
        _active[call.Id] = call;
        Interlocked.Increment(ref CallsStarted);

        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            Db.Exec(c, "INSERT INTO calls(id, conversation_id, video, started_by, meeting_id, status, invited, started_at, answered_at) VALUES($id, $c, $v, $me, $m, $s, $n, $at, $ans)",
                new { id = call.Id, c = call.ConversationId, v = call.Video ? 1 : 0, me = me.UserId, m = call.MeetingId, s = call.Status, n = members.Count - 1,
                    at = call.StartedAt.ToString("O"), ans = call.AnsweredAt?.ToString("O") }, tx);
            foreach (long u in members)
                Db.Exec(c, "INSERT INTO call_log(call_id, user_id, joined) VALUES($id, $u, $j)", new { id = call.Id, u, j = u == me.UserId ? 1 : 0 }, tx);
            tx.Commit();
        }

        var info = Info(call);
        var others = members.Where(x => x != me.UserId && !_people.EitherBlocked(x, me.UserId)).ToList();
        if (call.MeetingId == null)
        {
            _live.ToUsers(others, LiveTypes.CallRing, new { call = info });
            _ = RingTimeout(call.Id);
        }
        else _live.ToUsers(others, LiveTypes.CallUpdate, new { call = info });
        _live.ToUser(me.UserId, LiveTypes.CallUpdate, new { call = info });
        _people.PresenceMaybeChanged(me.UserId);
        _log.LogInformation("Call {Id}: {User} started a {Kind} call ({Members} people)", call.Id[..8], me.Username, call.Video ? "video" : "voice", members.Count);
        return new JoinCallResponse(info, IceServers(), me.SessionId);
    }

    private async Task RingTimeout(string callId)
    {
        await Task.Delay(RingTime);
        if (!_active.TryGetValue(callId, out var call)) return;
        lock (call)
        {
            if (call.Status != CallStatus.Ringing) return;
            call.Status = CallStatus.Missed;
        }
        Finish(call);
    }

    /// <summary>
    /// Rings everyone in the call's conversation who isn't in the call yet: people just added to the group,
    /// or someone who missed the first ring. Only someone in the call can do this.
    /// </summary>
    public CallInfo Ring(SessionUser me, string callId)
    {
        var call = Find(callId) ?? throw new ApiProblem(404, "not_found", "That call has ended.");
        if (!_chats.IsMember(call.ConversationId, me.UserId)) throw new ApiProblem(404, "not_found", "That call has ended.");
        List<long> ring;
        List<long> added;
        lock (call)
        {
            if (!call.Participants.ContainsKey(me.SessionId)) throw new ApiProblem(403, "not_in_call", "Join the call first.");
            if (call.Status is not (CallStatus.Ringing or CallStatus.Active)) throw new ApiProblem(410, "ended", "That call has ended.");
            var now = _chats.MemberIds(call.ConversationId);
            added = now.Where(x => !call.Members.Contains(x)).ToList();
            call.Members.AddRange(added);
            call.Members.RemoveAll(x => !now.Contains(x));
            var inCall = call.Participants.Values.Select(p => p.UserId).ToHashSet();
            ring = call.Members.Where(x => !inCall.Contains(x) && !_people.EitherBlocked(x, me.UserId)).ToList();
            foreach (long u in ring) call.Declined.Remove(u);
        }
        if (added.Count > 0)
        {
            using var c = _db.Open();
            foreach (long u in added)
                Db.Exec(c, "INSERT OR IGNORE INTO call_log(call_id, user_id, joined) VALUES($id, $u, 0)", new { id = call.Id, u });
        }
        var info = Info(call);
        _live.ToUsers(ring, LiveTypes.CallRing, new { call = info });
        _live.ToUsers(call.Members, LiveTypes.CallUpdate, new { call = info });
        return info;
    }

    public JoinCallResponse Join(SessionUser me, string callId)
    {
        var call = Find(callId) ?? throw new ApiProblem(404, "not_found", "That call has ended.");
        if (!call.Members.Contains(me.UserId)) throw new ApiProblem(404, "not_found", "That call has ended.");
        lock (call)
        {
            if (call.Status is not (CallStatus.Ringing or CallStatus.Active)) throw new ApiProblem(410, "ended", "That call has ended.");
            if (!call.Participants.ContainsKey(me.SessionId))
            {
                if (call.Participants.Count >= Protocol.MaxCallParticipants)
                    throw new ApiProblem(409, "call_full", $"Calls can have up to {Protocol.MaxCallParticipants} people.");
                call.Participants[me.SessionId] = new Participant(me.UserId, me.Username, DateTime.UtcNow);
                call.EverJoined.Add(me.UserId);
                call.Declined.Remove(me.UserId);
                if (call.Status == CallStatus.Ringing && me.UserId != call.StartedBy)
                {
                    call.Status = CallStatus.Active;
                    call.AnsweredAt = DateTime.UtcNow;
                }
            }
        }
        using (var c = _db.Open())
        {
            Db.Exec(c, "UPDATE calls SET status = $s, answered_at = $a WHERE id = $id", new { id = call.Id, s = call.Status, a = call.AnsweredAt?.ToString("O") });
            Db.Exec(c, "UPDATE call_log SET joined = 1 WHERE call_id = $id AND user_id = $u", new { id = call.Id, u = me.UserId });
        }
        var info = Info(call);
        _live.ToUsers(call.Members, LiveTypes.CallUpdate, new { call = info });
        _people.PresenceMaybeChanged(me.UserId);
        return new JoinCallResponse(info, IceServers(), me.SessionId);
    }

    public void Decline(SessionUser me, string callId)
    {
        var call = Find(callId);
        if (call == null || !call.Members.Contains(me.UserId)) return;
        bool end;
        lock (call)
        {
            if (call.Status != CallStatus.Ringing) return;
            call.Declined.Add(me.UserId);
            // One-on-one: the call is over. Groups: it ends when everyone invited said no.
            end = call.Members.Where(x => x != call.StartedBy).All(call.Declined.Contains);
            if (end) call.Status = CallStatus.Declined;
        }
        if (end) Finish(call);
        else _live.ToUsers(call.Members, LiveTypes.CallUpdate, new { call = Info(call) });
    }

    public void Leave(SessionUser me, string callId) => LeaveSession(callId, me.SessionId);

    /// <summary>A device's live connection dropped: it's out of any call it was in.</summary>
    public void SessionGone(string sessionId)
    {
        foreach (var call in _active.Values.Where(a => a.Participants.ContainsKey(sessionId)).ToList())
            LeaveSession(call.Id, sessionId);
    }

    private void LeaveSession(string callId, string sessionId)
    {
        var call = Find(callId);
        if (call == null) return;
        bool finished = false;
        long? userId = null;
        lock (call)
        {
            if (!call.Participants.Remove(sessionId, out var p)) return;
            userId = p.UserId;
            if (call.Status == CallStatus.Ringing && call.Participants.Count == 0) { call.Status = CallStatus.Canceled; finished = true; }
            else if (call.Status == CallStatus.Active)
            {
                // Meetings go on while anyone is there; other calls end when one person is left alone.
                int left = call.MeetingId != null ? call.Participants.Count : call.Participants.Values.Select(x => x.UserId).Distinct().Count();
                if (left <= (call.MeetingId != null ? 0 : 1)) { call.Status = CallStatus.Ended; finished = true; }
            }
        }
        if (finished) Finish(call);
        else _live.ToUsers(call.Members, LiveTypes.CallUpdate, new { call = Info(call) });
        if (userId is long u) _people.PresenceMaybeChanged(u);
    }

    private void Finish(ActiveCall call)
    {
        var remaining = call.Participants.Values.Select(p => p.UserId).ToList();
        call.Participants.Clear();
        _active.TryRemove(call.Id, out _);
        using (var c = _db.Open())
            Db.Exec(c, "UPDATE calls SET status = $s, ended_at = $now, answered_at = $a WHERE id = $id",
                new { id = call.Id, s = call.Status, now = Db.Now(), a = call.AnsweredAt?.ToString("O") });
        var info = Info(call, ended: true);
        _live.ToUsers(call.Members, LiveTypes.CallUpdate, new { call = info });
        foreach (var u in remaining.Distinct()) _people.PresenceMaybeChanged(u);
        _log.LogInformation("Call {Id}: {Status}", call.Id[..8], call.Status);
    }

    // ----- Signaling -----

    /// <summary>Passes a WebRTC offer, answer or ICE candidate to another device in the same call.</summary>
    public void Relay(SessionUser me, string callId, string toSession, JsonNode data)
    {
        var call = Find(callId) ?? throw new ApiProblem(404, "not_found", "That call has ended.");
        lock (call)
        {
            if (!call.Participants.ContainsKey(me.SessionId) || !call.Participants.ContainsKey(toSession))
                throw new ApiProblem(404, "not_in_call", "That device isn't in this call.");
        }
        _live.ToSession(toSession, LiveTypes.Signal, new { callId, from = me.SessionId, fromUser = me.Username, data });
    }

    // ----- Reading -----

    public CallInfo Get(SessionUser me, string callId)
    {
        if (Find(callId) is { } call && call.Members.Contains(me.UserId)) return Info(call);
        using var c = _db.Open();
        var found = LogQuery(c, me.UserId, "AND c.id = $id", new { me = me.UserId, id = callId, before = DateTime.MaxValue.ToString("O"), limit = 1 });
        return found.FirstOrDefault() ?? throw new ApiProblem(404, "not_found", "No such call.");
    }

    public CallLogResponse Log(SessionUser me, DateTime? before, int limit)
    {
        limit = Math.Clamp(limit, 1, 200);
        using var c = _db.Open();
        var list = LogQuery(c, me.UserId, "", new { me = me.UserId, before = (before ?? DateTime.UtcNow.AddYears(1)).ToUniversalTime().ToString("O"), limit = limit + 1 });
        bool more = list.Count > limit;
        if (more) list.RemoveAt(list.Count - 1);
        // Calls in progress show their live state
        return new CallLogResponse(list.Select(x => Find(x.Id) is { } a ? Info(a) : x).ToList(), more);
    }

    public void ClearLog(SessionUser me)
    {
        using var c = _db.Open();
        Db.Exec(c, "UPDATE call_log SET hidden = 1 WHERE user_id = $me", new { me = me.UserId });
    }

    private static List<CallInfo> LogQuery(Microsoft.Data.Sqlite.SqliteConnection c, long me, string extra, object args)
    {
        var rows = Db.Query(c, $"""
            SELECT c.id, c.conversation_id, c.video, (SELECT username FROM users WHERE id = c.started_by), c.started_at, c.answered_at, c.ended_at,
                   c.status, c.meeting_id, c.invited
            FROM call_log l JOIN calls c ON c.id = l.call_id
            WHERE l.user_id = $me AND l.hidden = 0 AND c.started_at < $before {extra}
            ORDER BY c.started_at DESC LIMIT $limit
            """, r => (Id: r.GetString(0), Conv: r.GetString(1), Video: r.GetInt64(2) != 0, By: r.IsDBNull(3) ? "" : r.GetString(3), Started: Db.Date(r, 4)!.Value,
                Answered: Db.Date(r, 5), Ended: Db.Date(r, 6), Status: r.GetString(7), Meeting: r.IsDBNull(8) ? null : r.GetString(8), Invited: r.GetInt32(9)), args);
        return rows.Select(x =>
        {
            var who = Db.Query(c, "SELECT u.username FROM call_log l JOIN users u ON u.id = l.user_id WHERE l.call_id = $id AND l.joined = 1",
                r => new CallParticipant(r.GetString(0), "", x.Answered ?? x.Started), new { id = x.Id });
            return new CallInfo(x.Id, x.Conv, x.Video, x.By, x.Started, x.Answered, x.Ended, x.Status, who, x.Meeting, x.Invited);
        }).ToList();
    }

    private ActiveCall? Find(string callId) => callId != null && _active.TryGetValue(callId, out var c) ? c : null;

    private CallInfo Info(ActiveCall a, bool ended = false)
    {
        List<CallParticipant> parts;
        lock (a)
        {
            parts = ended
                ? a.EverJoined.Select(u => new CallParticipant(_people.NameOf(u), "", a.AnsweredAt ?? a.StartedAt)).ToList()
                : a.Participants.Select(kv => new CallParticipant(kv.Value.Username, kv.Key, kv.Value.JoinedAt)).ToList();
        }
        return new CallInfo(a.Id, a.ConversationId, a.Video, a.StartedByName, a.StartedAt, a.AnsweredAt, ended ? DateTime.UtcNow : null, a.Status,
            parts, a.MeetingId, a.Members.Count - 1);
    }
}
