using RingHawk.Core;

namespace RingHawk.Server;

/// <summary>RingHawk's people, chat, calling, meeting and voicemail endpoints: /api/v1/… (see server/PROTOCOL.md).</summary>
public static class MessagingApi
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/v1");

        // ----- Live connection -----

        api.Map("/live", async (HttpContext http, LiveHub live) =>
        {
            if (!http.WebSockets.IsWebSocketRequest) throw new ApiProblem(400, "bad_request", "Connect with a WebSocket.");
            await live.Serve(http, User(http));
        });

        // ----- Me -----

        api.MapGet("/me", (People p, HttpContext http) => p.Profile(User(http)));
        api.MapPut("/me", (ProfileRequest r, People p, HttpContext http) => p.UpdateProfile(User(http), r));
        api.MapPut("/me/status", (StatusRequest r, People p, HttpContext http) => p.SetStatus(User(http), r));
        api.MapPut("/me/privacy", (PrivacySettings r, People p, HttpContext http) => p.SetPrivacy(User(http), r));
        api.MapPut("/me/avatar", async (People p, HttpContext http) =>
        {
            var me = User(http);
            using var ms = new MemoryStream();
            await http.Request.Body.CopyToAsync(ms, http.RequestAborted);
            p.SetAvatar(me, ms.ToArray());
            return Results.Ok(new { ok = true });
        });
        api.MapDelete("/me/avatar", (People p, HttpContext http) =>
        {
            p.SetAvatar(User(http), null);
            return Results.Ok(new { ok = true });
        });

        // ----- People -----

        api.MapGet("/users", (string? q, People p, HttpContext http) => p.Search(User(http), q));
        api.MapGet("/users/{name}", (string name, People p, HttpContext http) => p.UserByName(User(http), name));
        api.MapGet("/users/{name}/avatar", (string name, People p, HttpContext http) =>
            p.Avatar(User(http), name) is { } png ? Results.File(png, "image/png") : throw new ApiProblem(404, "not_found", "No picture."));

        // ----- Contacts -----

        api.MapGet("/contacts", (People p, HttpContext http) => p.Contacts(User(http)));
        api.MapPost("/contacts", (ContactRequest r, People p, HttpContext http) => p.Add(User(http), r.Username));
        api.MapPost("/contacts/{name}/accept", (string name, People p, HttpContext http) => p.Accept(User(http), name));
        api.MapDelete("/contacts/{name}", (string name, People p, HttpContext http) =>
        {
            p.Remove(User(http), name);
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/contacts/{name}/block", (string name, People p, HttpContext http) => p.Block(User(http), name));
        api.MapPost("/contacts/{name}/unblock", (string name, People p, HttpContext http) =>
        {
            p.Unblock(User(http), name);
            return Results.Ok(new { ok = true });
        });
        api.MapPut("/contacts/{name}/favorite", (string name, FavoriteRequest r, People p, HttpContext http) => p.SetFavorite(User(http), name, r.Favorite));

        // ----- Conversations -----

        var conv = api.MapGroup("/conversations");
        conv.MapGet("", (Chats c, HttpContext http) => c.List(User(http)));
        conv.MapPost("", (CreateConversationRequest r, Chats c, HttpContext http) => c.Create(User(http), r));
        conv.MapGet("/{id}", (string id, Chats c, HttpContext http) => c.Get(User(http), id));
        conv.MapGet("/{id}/keys", (string id, Chats c, HttpContext http) => c.Keys(User(http), id));
        conv.MapPost("/{id}/members", (string id, MembersRequest r, Chats c, HttpContext http) => c.ChangeMembers(User(http), id, r));
        conv.MapPut("/{id}/title", (string id, TitleRequest r, Chats c, HttpContext http) => c.SetTitle(User(http), id, r.SealedTitle));
        conv.MapPut("/{id}/mute", (string id, MuteRequest r, Chats c, HttpContext http) => c.Mute(User(http), id, r.Muted));
        conv.MapDelete("/{id}", (string id, Chats c, HttpContext http) =>
        {
            c.Leave(User(http), id);
            return Results.Ok(new { ok = true });
        });

        conv.MapGet("/{id}/messages", (string id, long? after, long? before, int? limit, Chats c, HttpContext http) =>
            c.Messages(User(http), id, after, before, limit ?? 100));
        conv.MapPost("/{id}/messages", (string id, SendMessageRequest r, Chats c, HttpContext http) => c.Send(User(http), id, r));
        conv.MapPut("/{id}/messages/{messageId}", (string id, string messageId, EditMessageRequest r, Chats c, HttpContext http) =>
        {
            c.Edit(User(http), id, messageId, r.Payload);
            return Results.Ok(new { ok = true });
        });
        conv.MapDelete("/{id}/messages/{messageId}", (string id, string messageId, Chats c, HttpContext http) =>
        {
            c.Delete(User(http), id, messageId);
            return Results.Ok(new { ok = true });
        });
        conv.MapPost("/{id}/read", (string id, ReadRequest r, Chats c, HttpContext http) =>
        {
            c.MarkRead(User(http), id, r.Seq);
            return Results.Ok(new { ok = true });
        });
        conv.MapPut("/{id}/blobs/{blobId}", async (string id, string blobId, Chats c, HttpContext http) =>
            await c.SaveBlob(User(http), id, blobId, http.Request.Body, http.RequestAborted));

        api.MapGet("/blobs/{id}", (string id, Chats c, HttpContext http) =>
            Results.File(c.BlobPath(User(http), id), "application/octet-stream"));

        // ----- Calls -----

        var calls = api.MapGroup("/calls");
        calls.MapPost("", (StartCallRequest r, Calls c, HttpContext http) => c.Start(User(http), r));
        calls.MapGet("", (DateTime? before, int? limit, Calls c, HttpContext http) => c.Log(User(http), before, limit ?? 50));
        calls.MapDelete("", (Calls c, HttpContext http) =>
        {
            c.ClearLog(User(http));
            return Results.Ok(new { ok = true });
        });
        calls.MapGet("/ice", (Calls c, HttpContext http) => { User(http); return c.IceServers(); });
        calls.MapGet("/{id}", (string id, Calls c, HttpContext http) => c.Get(User(http), id));
        calls.MapPost("/{id}/join", (string id, Calls c, HttpContext http) => c.Join(User(http), id));
        calls.MapPost("/{id}/ring", (string id, Calls c, HttpContext http) => c.Ring(User(http), id));
        calls.MapPost("/{id}/decline", (string id, Calls c, HttpContext http) =>
        {
            c.Decline(User(http), id);
            return Results.Ok(new { ok = true });
        });
        calls.MapPost("/{id}/leave", (string id, Calls c, HttpContext http) =>
        {
            c.Leave(User(http), id);
            return Results.Ok(new { ok = true });
        });

        // ----- Meetings -----

        api.MapGet("/meetings", (Meetings m, HttpContext http) => m.List(User(http)));
        api.MapPost("/meetings", (CreateMeetingRequest r, Meetings m, HttpContext http) => m.Create(User(http), r));
        api.MapPut("/meetings/{id}", (string id, UpdateMeetingRequest r, Meetings m, HttpContext http) => m.Update(User(http), id, r));
        api.MapGet("/meetings/code/{code}", (string code, Meetings m, HttpContext http) => m.ByCode(User(http), code));

        // ----- Voicemail -----

        api.MapGet("/voicemail", (Chats c, HttpContext http) => c.Voicemail(User(http)));
        api.MapPut("/voicemail/{id}/heard", (string id, HeardRequest r, Chats c, HttpContext http) =>
        {
            c.SetHeard(User(http), id, r.Heard);
            return Results.Ok(new { ok = true });
        });
        api.MapDelete("/voicemail/{id}", (string id, Chats c, HttpContext http) =>
        {
            c.HideVoicemail(User(http), id);
            return Results.Ok(new { ok = true });
        });
    }

    public sealed record HeardRequest(bool Heard);

    private static SessionUser User(HttpContext http) =>
        http.Items["user"] as SessionUser ?? throw new ApiProblem(401, "unauthorized", "You're signed out. Sign in again.");
}
