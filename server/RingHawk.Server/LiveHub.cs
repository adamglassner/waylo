using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RingHawk.Core;

namespace RingHawk.Server;

/// <summary>
/// The live connections (WebSocket /api/v1/live), one per signed-in device. Delivers events (new messages, typing,
/// presence, ringing calls, call signaling) the moment they happen, and knows who is online right now.
/// </summary>
public sealed class LiveHub(IServiceProvider services, ILogger<LiveHub> log)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed class Connection(SessionUser user, WebSocket socket)
    {
        public SessionUser User { get; } = user;
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public volatile bool Idle;
        public DateTime ConnectedAt { get; } = DateTime.UtcNow;
    }

    private readonly ConcurrentDictionary<string, Connection> _connections = new();
    public long EventsSent;

    public int ConnectionCount => _connections.Count;
    public int OnlineUserCount => _connections.Values.Select(c => c.User.UserId).Distinct().Count();
    public bool IsOnline(long userId) => _connections.Values.Any(c => c.User.UserId == userId);
    /// <summary>Online, and at least one of their devices is in use (not idle).</summary>
    public bool IsActive(long userId) => _connections.Values.Any(c => c.User.UserId == userId && !c.Idle);
    public bool IsConnected(string sessionId) => _connections.ContainsKey(sessionId);
    public IReadOnlyList<string> SessionsOf(long userId) => _connections.Values.Where(c => c.User.UserId == userId).Select(c => c.User.SessionId).ToList();

    /// <summary>Accepts a WebSocket from a signed-in device and serves it until it closes.</summary>
    public async Task Serve(HttpContext http, SessionUser user)
    {
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var conn = new Connection(user, socket);
        // One connection per session: a reconnect replaces the old one.
        if (_connections.TryRemove(user.SessionId, out var old))
            try { old.Socket.Abort(); } catch { }
        bool wasOnline = IsOnline(user.UserId);
        _connections[user.SessionId] = conn;
        log.LogDebug("Live: {User} connected ({Session})", user.Username, user.SessionId);
        await Send(conn, Event(LiveTypes.Hello, new { sessionId = user.SessionId, username = user.Username }));
        if (!wasOnline) People.PresenceMaybeChanged(user.UserId);

        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open && !http.RequestAborted.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, http.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + result.Count > 256 * 1024) break; // nothing a device sends is this big
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                await Handle(conn, text);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            if (_connections.TryGetValue(user.SessionId, out var current) && current == conn)
                _connections.TryRemove(user.SessionId, out _);
            log.LogDebug("Live: {User} disconnected ({Session})", user.Username, user.SessionId);
            Calls.SessionGone(user.SessionId);
            if (!IsOnline(user.UserId)) People.PresenceMaybeChanged(user.UserId);
            if (socket.State == WebSocketState.Open)
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        }
    }

    private People People => services.GetRequiredService<People>();
    private Chats Chats => services.GetRequiredService<Chats>();
    private Calls Calls => services.GetRequiredService<Calls>();

    private async Task Handle(Connection conn, string text)
    {
        JsonObject? cmd;
        try { cmd = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { return; }
        string? type = cmd?["type"]?.GetValue<string>();
        try
        {
            switch (type)
            {
                case LiveTypes.Ping:
                    await Send(conn, Event("pong", new { }));
                    break;
                case LiveTypes.SendTyping:
                    if (cmd!["conversationId"]?.GetValue<string>() is string convId)
                        Chats.Typing(conn.User, convId);
                    break;
                case LiveTypes.SetIdle:
                    bool idle = cmd!["idle"]?.GetValue<bool>() == true;
                    if (conn.Idle != idle)
                    {
                        conn.Idle = idle;
                        People.PresenceMaybeChanged(conn.User.UserId);
                    }
                    break;
                case LiveTypes.SendSignal:
                    string? callId = cmd!["callId"]?.GetValue<string>(), to = cmd["to"]?.GetValue<string>();
                    var data = cmd["data"];
                    if (callId != null && to != null && data != null)
                        Calls.Relay(conn.User, callId, to, data.DeepClone());
                    break;
            }
        }
        catch (ApiProblem p)
        {
            await Send(conn, Event(LiveTypes.Error, new { error = p.Error, message = p.Message }));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            await Send(conn, Event(LiveTypes.Error, new { error = "bad_request", message = "That command couldn't be read." }));
        }
    }

    // ----- Sending -----

    /// <summary>{ type, ...fields } as JSON text.</summary>
    public static string Event(string type, object fields)
    {
        var obj = JsonSerializer.SerializeToNode(fields, Json) as JsonObject ?? new JsonObject();
        var result = new JsonObject { ["type"] = type };
        foreach (var kv in obj.ToList())
        {
            obj.Remove(kv.Key);
            result[kv.Key] = kv.Value;
        }
        return result.ToJsonString();
    }

    public void ToUser(long userId, string type, object fields) => ToUsers([userId], type, fields);

    public void ToUsers(IEnumerable<long> userIds, string type, object fields, string? exceptSession = null)
    {
        var ids = userIds.ToHashSet();
        if (ids.Count == 0) return;
        string text = Event(type, fields);
        foreach (var conn in _connections.Values)
            if (ids.Contains(conn.User.UserId) && conn.User.SessionId != exceptSession)
                _ = Send(conn, text);
    }

    public bool ToSession(string sessionId, string type, object fields)
    {
        if (!_connections.TryGetValue(sessionId, out var conn)) return false;
        _ = Send(conn, Event(type, fields));
        return true;
    }

    /// <summary>Closes a device's live connection (signed out, account turned off).</summary>
    public void Drop(Func<SessionUser, bool> which)
    {
        foreach (var conn in _connections.Values.Where(c => which(c.User)).ToList())
        {
            _connections.TryRemove(conn.User.SessionId, out _);
            try { _ = conn.Socket.CloseAsync((WebSocketCloseStatus)4401, "signed out", CancellationToken.None); } catch { }
        }
    }

    private async Task Send(Connection conn, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (!await conn.SendLock.WaitAsync(TimeSpan.FromSeconds(10))) return;
        try
        {
            if (conn.Socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await conn.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token);
                Interlocked.Increment(ref EventsSent);
            }
        }
        catch { try { conn.Socket.Abort(); } catch { } }
        finally { conn.SendLock.Release(); }
    }
}
