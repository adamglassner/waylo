using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RingHawk.Core;

/// <summary>
/// The app's always-on connection to the server (WebSocket /api/v1/live): new messages, typing, read receipts,
/// presence, contact requests, ringing calls and call signaling arrive here. Reconnects by itself (1 s, 2 s, 4 s … 30 s)
/// and raises <see cref="Connected"/> every time it's back, so the app can catch up on anything it missed.
/// </summary>
public sealed class LiveClient : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<WebSocket>> _connect;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private WebSocket? _socket;
    private Task? _loop;

    /// <summary>Every event from the server: (type, the whole JSON object).</summary>
    public event Action<string, JsonObject>? Event;
    /// <summary>Connected (again). The argument is this device's session id.</summary>
    public event Action<string>? Connected;
    /// <summary>Lost the connection; the reason is for logs. It keeps retrying unless the sign-in stopped working.</summary>
    public event Action<string>? Disconnected;
    /// <summary>The server refused the token (signed out elsewhere, account turned off). The client stops retrying.</summary>
    public event Action? SignedOut;

    public bool IsConnected => _socket?.State == WebSocketState.Open;
    public string? SessionId { get; private set; }

    /// <param name="connect">Opens a signed-in WebSocket (tests pass the test host's client).</param>
    public LiveClient(Func<CancellationToken, Task<WebSocket>> connect) => _connect = connect;

    /// <summary>A live client for a server address and session token, using <see cref="ClientWebSocket"/>.</summary>
    public static LiveClient For(SyncApiClient api) => new(async ct =>
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + api.Token);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await ws.ConnectAsync(api.LiveUri, ct);
        return ws;
    });

    public void Start() => _loop ??= Task.Run(RunAsync);

    private async Task RunAsync()
    {
        int failures = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                _socket = await _connect(connectTimeout.Token);
                failures = 0;
                if (await ReceiveAsync(_socket, _stop.Token))
                {
                    SignedOut?.Invoke();
                    break;
                }
                Disconnected?.Invoke("closed");
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception e) when (e.Message.Contains("401"))
            {
                SignedOut?.Invoke();
                break;
            }
            catch (Exception e)
            {
                Disconnected?.Invoke(e.Message);
            }
            finally
            {
                _socket?.Dispose();
                _socket = null;
                SessionId = null;
            }
            if (_stop.IsCancellationRequested) break;
            failures++;
            var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures - 1, 5))));
            try { await Task.Delay(delay, _stop.Token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Reads events until the connection closes. True when the server closed it because the sign-in ended.</summary>
    private async Task<bool> ReceiveAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return ws.CloseStatus == (WebSocketCloseStatus)4401;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            JsonObject? obj;
            try { obj = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { continue; }
            if (obj?["type"]?.GetValue<string>() is not string type) continue;
            if (type == LiveTypes.Hello)
            {
                SessionId = obj["sessionId"]?.GetValue<string>();
                Connected?.Invoke(SessionId ?? "");
            }
            try { Event?.Invoke(type, obj); } catch { /* a handler's problem isn't the connection's */ }
        }
        return false;
    }

    /// <summary>Sends a command ({ type, ...fields }). Returns false when not connected (nothing is queued).</summary>
    public async Task<bool> SendAsync(string type, object? fields = null, CancellationToken ct = default)
    {
        var ws = _socket;
        if (ws?.State != WebSocketState.Open) return false;
        var obj = fields == null ? new JsonObject() : JsonSerializer.SerializeToNode(fields, SyncApiClient.Json)!.AsObject();
        obj["type"] = type;
        byte[] bytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
        await _sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        finally { _sendLock.Release(); }
    }

    public Task<bool> SendTypingAsync(string conversationId) => SendAsync(LiveTypes.SendTyping, new { conversationId });
    public Task<bool> SendSignalAsync(string callId, string toSessionId, JsonNode data) => SendAsync(LiveTypes.SendSignal, new { callId, to = toSessionId, data });
    public Task<bool> SetIdleAsync(bool idle) => SendAsync(LiveTypes.SetIdle, new { idle });

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            if (_socket?.State == WebSocketState.Open)
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { }
        if (_loop != null) try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        _socket?.Dispose();
        _stop.Dispose();
    }
}
