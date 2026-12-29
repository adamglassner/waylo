using System.Text.Json;

namespace RingHawk.Core;

// RingHawk messaging, calling and presence messages (JSON, camelCase). See server/PROTOCOL.md.
// Anything a person wrote (messages, files, voicemail, group and meeting names) is sealed end to end; the server
// sees who talks to whom and when, but not what is said.

// ----- People -----

/// <summary>"available", "away", "busy" or "offline". People who chose "invisible" show as offline to others.</summary>
public static class Presence
{
    public const string Available = "available", Away = "away", Busy = "busy", Offline = "offline", Invisible = "invisible";
    public static bool IsSettable(string? s) => s is Available or Away or Busy or Invisible;
}

public sealed record UserCard(string Username, string DisplayName, string IdentityKey, string Presence, string? StatusMessage,
    bool HasAvatar, DateTime? LastSeen);

public sealed record ProfileResponse(string Username, string DisplayName, string? StatusMessage, string Status, bool HasAvatar,
    PrivacySettings Privacy, string IdentityKey);

public sealed record ProfileRequest(string? DisplayName, string? StatusMessage);
public sealed record StatusRequest(string Status, string? StatusMessage);

/// <summary>Who can call and message you, whether others see when you've read messages, and whether people can find you by name.</summary>
public sealed record PrivacySettings(string WhoCanCall, bool ReadReceipts, bool Discoverable)
{
    public const string ContactsOnly = "contacts", Everyone = "everyone";
    public static readonly PrivacySettings Default = new(ContactsOnly, true, true);
}

// ----- Contacts -----

public static class ContactState
{
    public const string Accepted = "accepted", Incoming = "incoming", Outgoing = "outgoing", Blocked = "blocked";
}

public sealed record ContactEntry(UserCard User, string State, DateTime Since, bool Favorite);
public sealed record ContactRequest(string Username);
public sealed record FavoriteRequest(bool Favorite);
public sealed record UserSearchResponse(List<UserCard> Users);

// ----- Conversations -----

public static class ConversationKind
{
    public const string Direct = "direct", Group = "group", Meeting = "meeting";
}

public sealed record MemberInfo(string Username, string DisplayName, string IdentityKey, long ReadSeq, string Role);

/// <summary>A conversation as one member sees it. <see cref="WrappedKey"/> is that member's box for the current epoch.</summary>
public sealed record ConversationSummary(string Id, string Kind, string? SealedTitle, int Epoch, string? WrappedKey,
    List<MemberInfo> Members, long LastSeq, DateTime? LastAt, string? LastSender, long ReadSeq, int Unread, bool Muted, DateTime CreatedAt);

/// <summary>New conversation. <see cref="WrappedKeys"/>: username → conversation key boxed for that member (epoch 1), the creator included.</summary>
public sealed record CreateConversationRequest(string Id, string Kind, List<string> Members, string? SealedTitle, Dictionary<string, string> WrappedKeys);

/// <summary>Adding or removing people starts a new epoch: the client sends the new key boxed for everyone who stays.</summary>
public sealed record MembersRequest(List<string>? Add, List<string>? Remove, int NewEpoch, Dictionary<string, string> WrappedKeys, string? SealedTitle);
public sealed record TitleRequest(string? SealedTitle);
public sealed record MuteRequest(bool Muted);

public sealed record ConversationKey(int Epoch, string Wrapped);
public sealed record ConversationKeysResponse(List<ConversationKey> Keys);

// ----- Messages -----

public static class MessageKind
{
    /// <summary>Text, files, images: anything typed or shared in a chat.</summary>
    public const string Message = "message";
    /// <summary>A recorded voice or video message left after an unanswered call.</summary>
    public const string Voicemail = "voicemail";
    public static bool IsValid(string? k) => k is Message or Voicemail;
}

public sealed record MessageEnvelope(string ConversationId, long Seq, string Id, string Sender, int Epoch, string Kind,
    string? Payload, DateTime SentAt, DateTime? EditedAt, bool Deleted);

public sealed record SendMessageRequest(string Id, int Epoch, string Payload, string? Kind, List<string>? Blobs);
public sealed record SendMessageResponse(long Seq, DateTime SentAt);
public sealed record EditMessageRequest(string Payload);
public sealed record MessagesResponse(List<MessageEnvelope> Messages, bool More);
public sealed record ReadRequest(long Seq);
public sealed record BlobResponse(string Id, long Size);

/// <summary>What's inside a sealed message (JSON). Only devices of the conversation's members can read it.</summary>
public sealed record MessageBody(string Type, string? Text = null, FileRef? File = null, string? ReplyTo = null, string? Reaction = null);

public static class BodyType
{
    public const string Text = "text", File = "file", Image = "image", Voicemail = "voicemail", Reaction = "reaction";
}

/// <summary>A shared file: the blob on the server, plus the key that opens it (inside the sealed message).</summary>
public sealed record FileRef(string BlobId, string Name, long Size, string Mime, string Key, int? DurationSeconds = null, bool Video = false);

// ----- Calls -----

public static class CallStatus
{
    public const string Ringing = "ringing", Active = "active", Ended = "ended", Missed = "missed", Declined = "declined", Canceled = "canceled";
}

public sealed record IceServer(List<string> Urls, string? Username = null, string? Credential = null);

public sealed record CallParticipant(string Username, string SessionId, DateTime JoinedAt);

public sealed record CallInfo(string Id, string ConversationId, bool Video, string StartedBy, DateTime StartedAt, DateTime? AnsweredAt,
    DateTime? EndedAt, string Status, List<CallParticipant> Participants, string? MeetingId, int Invited);

public sealed record StartCallRequest(string ConversationId, bool Video, string? MeetingId);

/// <summary>Returned when starting or joining a call: the call, how to connect (STUN/TURN), and who's already in it.</summary>
public sealed record JoinCallResponse(CallInfo Call, List<IceServer> IceServers, string MySessionId);

public sealed record CallLogResponse(List<CallInfo> Calls, bool More);

// ----- Meetings -----

public sealed record MeetingInfo(string Id, string Code, string ConversationId, string? SealedTitle, string Host, DateTime StartsAt,
    int DurationMinutes, bool Canceled, string? ActiveCallId, DateTime CreatedAt);

public sealed record CreateMeetingRequest(string ConversationId, DateTime StartsAt, int DurationMinutes);
public sealed record UpdateMeetingRequest(DateTime? StartsAt, int? DurationMinutes, bool? Canceled);
public sealed record MeetingsResponse(List<MeetingInfo> Meetings);

// ----- Voicemail -----

public sealed record VoicemailEntry(MessageEnvelope Message, bool Heard);
public sealed record VoicemailResponse(List<VoicemailEntry> Voicemail);

// ----- Live connection (WebSocket /api/v1/live) -----

/// <summary>
/// One JSON object per WebSocket text message: { "type": "...", ...fields }. Server → device events and device →
/// server commands share this shape. See <see cref="LiveTypes"/>.
/// </summary>
public static class LiveTypes
{
    // server → device
    public const string Hello = "hello";                 // { sessionId, username }
    public const string Message = "message";             // { message: MessageEnvelope }
    public const string MessageEdited = "message.edited";
    public const string MessageDeleted = "message.deleted"; // { conversationId, id }
    public const string Read = "read";                   // { conversationId, username, seq }
    public const string Typing = "typing";               // { conversationId, username }
    public const string PresenceChanged = "presence";    // { user: UserCard }
    public const string Contact = "contact";             // { contact: ContactEntry } or { username, removed: true }
    public const string Conversation = "conversation";   // { conversationId } (new or changed: fetch it)
    public const string CallRing = "call.ring";          // { call: CallInfo }
    public const string CallUpdate = "call.update";      // { call: CallInfo } (someone joined, left, answered elsewhere, ended)
    public const string Signal = "signal";               // { callId, from (sessionId), fromUser, data }
    public const string Meeting = "meeting";             // { meeting: MeetingInfo }
    public const string Voicemail = "voicemail";         // { message: MessageEnvelope }
    public const string Error = "error";                 // { error, message }

    // device → server
    public const string SendTyping = "typing";           // { conversationId }
    public const string SendSignal = "signal";           // { callId, to (sessionId), data }
    public const string SetIdle = "idle";                // { idle: bool } (auto away)
    public const string Ping = "ping";
}

public sealed record LiveEnvelope(string Type, JsonElement Data);
