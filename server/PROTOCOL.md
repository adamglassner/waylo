# RingHawk protocol (version 1)

How RingHawk talks to RingHawk Server. The reference code is [`RingHawk.Core`](RingHawk.Core) (C#, used by the
server, its tests and the Windows app). [`test-vectors.json`](test-vectors.json) has fixed inputs and outputs (made
by [`tools/make-test-vectors.py`](tools/make-test-vectors.py) with Python's `cryptography`) that the C# code is
tested against, so another app can check its own code the same way.

## Encryption

Messages, files, voicemail and chat names are sealed on the device. The server sees usernames, display names,
profile pictures, who is in which chat, when messages were sent and how big they are, and who called whom.

| Step | How |
| --- | --- |
| Password → secrets | PBKDF2-HMAC-SHA256(password, random 16-byte salt, iterations; default 600,000, server accepts 100,000–10,000,000) → 64 bytes. The first 32 are the **auth secret** (sent to the server, which stores a salted hash of it). The last 32 are the **key-encryption key** (never leaves the device). |
| Data key | 32 random bytes made when the account is created. Stored on the server only wrapped: `Seal(KEK, dataKey, "rh-key-v1")`. |
| Seal | AES-256-GCM with a random 12-byte nonce and the given associated data. Written as `"v1." + base64(nonce ‖ ciphertext ‖ 16-byte tag)`. |
| Records | `Seal(dataKey, UTF-8 JSON, "rh-rec-v1:{collection}:{id}")`, so a sealed record can't be moved to another id. |
| Files | The same, as raw bytes (`nonce ‖ ciphertext ‖ tag`), with `"rh-file-v1:{name}"`. |
| Recovery key | 20 random bytes, shown as base32 in groups of four (`GIZT-INJW-…`). HKDF-SHA256 (empty salt) gives a recovery auth secret (info `rh-recovery-auth`) and a recovery KEK (info `rh-recovery-kek`). The server stores a hash of the first and the data key sealed with the second. |

| Identity key | A P-256 key pair made when the account is created. The public half (SubjectPublicKeyInfo, base64) is public; the private half is stored as `Seal(dataKey, pkcs8, "rh-identity-v1")`. |
| Box (to one person) | Ephemeral P-256 key → ECDH with the recipient's identity key → HKDF-SHA256(salt = ephemeral SPKI ‖ recipient SPKI, info `rh-box-v1`) → AES-256-GCM. Written as `"b1." + base64(ephemeral SPKI (91 bytes) ‖ nonce ‖ ciphertext ‖ tag)`. |
| Chat key | 32 random bytes per chat and **epoch**. Boxed for each member with AAD `rh-convkey-v1:{chat}:{epoch}`. Adding or removing people starts a new epoch with a new key; old messages keep their old epoch's key. |
| Messages | `Seal(chatKey, JSON body, "rh-msg-v1:{chat}:{message id}")`. The body is `type` (`text`, `image`, `file`, `voicemail`, `reaction`), `text?`, `file?`, `replyTo?`, `reaction?`. |
| Files | Each file gets its own random key: `SealBytes(fileKey, bytes, "rh-blob-v1:{blob id}")`. The file key travels inside the message body (`file: blobId, name, size, mime, key, durationSeconds?, video`). |
| Chat names | `Seal(chatKey, name, "rh-title-v1:{chat}")`. |
| Safety numbers | Shown in the app to compare in person: a hash of both identity keys, as 12 groups of 5 digits. |

Changing the password re-wraps the same data key, so nothing has to be encrypted again. Using the recovery key
sets a new password the same way.

## API

JSON over HTTP(S), camelCase, under `/api/v1`. Errors are `{"error": "<code>", "message": "<sentence a person can read>"}`
with a 4xx/5xx status. Signed-in calls send `Authorization: Bearer <token>`; a token belongs to one device and lasts
180 days from its last use. `401` means the device was signed out (password changed, recovery used, or the admin
signed it out). `503` with `paused` means the admin stopped syncing; devices keep their changes and try later.

| Call | Body → answer |
| --- | --- |
| `GET /info` | → `name, version, openSignup, syncing, protocolVersion` |
| `POST /auth/prelogin` | `username` → `kdfSalt, iterations` (unknown usernames get a stable made-up salt) |
| `POST /auth/register` | `username, inviteCode?, authSecret, kdfSalt, iterations, wrappedKey, recoveryAuthSecret, recoveryWrappedKey, device` → session |
| `POST /auth/login` | `username, authSecret, device` → session |
| `POST /auth/recover/start` | `username, recoveryAuthSecret` → `recoveryWrappedKey` |
| `POST /auth/recover/finish` | `username, recoveryAuthSecret, newAuthSecret, kdfSalt, iterations, wrappedKey, device` → session (other devices are signed out) |
| `POST /auth/password` | `currentAuthSecret, newAuthSecret, kdfSalt, iterations, wrappedKey` (other devices are signed out) |
| `POST /auth/logout` | signs this device out |
| `GET /account` | → `username, createdAt, records, fileBytes, devices[id, name, platform, appVersion, lastSeen, isThisDevice]` |
| `DELETE /account/devices/{id}` | signs that device out |
| `GET /sync/changes?since=N` | → `changes[collection, id, seq, modified, deleted, payload?], latest, more` (up to 1,000, oldest first) |
| `POST /sync/push` | `changes[collection, id, modified, deleted, payload?]` (up to 500) → `results[collection, id, status, seq], latest` |
| `PUT /files/{name}` | sealed bytes (up to 50 MB) |
| `GET`/`HEAD /files/{name}` | → sealed bytes, or 404 |
| `DELETE /files/{name}` | |

A session is `token, username, wrappedKey, kdfSalt, iterations, latestSeq, displayName, identityPublic, identitySealed,
sessionId`. Registering also sends `displayName, identityPublic, identitySealed`. `device` is `name, platform, appVersion`.

### People, chats, calls

| Call | Body → answer |
| --- | --- |
| `GET`/`PUT /me` | profile: `username, displayName, statusMessage, status, hasAvatar, privacy, identityKey` |
| `PUT /me/status` | `status` (`available`, `away`, `busy`, `invisible`), `statusMessage?` |
| `PUT /me/privacy` | `whoCanCall` (`contacts`, `everyone`), `readReceipts`, `discoverable` |
| `PUT`/`DELETE /me/avatar` | a PNG (up to 512 KB) |
| `GET /users?q=` · `GET /users/{name}` · `GET /users/{name}/avatar` | user cards: `username, displayName, identityKey, presence, statusMessage, hasAvatar, lastSeen` |
| `GET /contacts` · `POST /contacts` (`username`) | contacts: `user, state` (`accepted`, `incoming`, `outgoing`, `blocked`), `since, favorite` |
| `POST /contacts/{name}/accept` · `DELETE /contacts/{name}` · `POST /contacts/{name}/block` · `POST /contacts/{name}/unblock` · `PUT /contacts/{name}/favorite` | |
| `GET`/`POST /conversations` | create: `id, kind` (`direct`, `group`, `meeting`), `members, sealedTitle?, wrappedKeys` (username → boxed chat key) |
| `GET /conversations/{id}` · `GET /conversations/{id}/keys` | summary (members with read positions, epoch, unread, muted) · every epoch's boxed key for you |
| `POST /conversations/{id}/members` | `add?, remove?, newEpoch, wrappedKeys, sealedTitle?` (only the owner removes others) |
| `PUT /conversations/{id}/title` · `PUT /conversations/{id}/mute` · `DELETE /conversations/{id}` (leave) | |
| `GET /conversations/{id}/messages?before=&after=&limit=` | `messages[conversationId, seq, id, sender, epoch, kind, payload, sentAt, editedAt, deleted], more` |
| `POST /conversations/{id}/messages` | `id, epoch, payload, kind?` (`message`, `voicemail`), `blobs?` → `seq, sentAt` |
| `PUT`/`DELETE /conversations/{id}/messages/{mid}` | edit (`payload`) or delete for everyone (your own messages) |
| `POST /conversations/{id}/read` | `seq` |
| `PUT /conversations/{id}/blobs/{blob}` · `GET /blobs/{blob}` | sealed file bytes (up to 100 MB) |
| `POST /calls` | `conversationId, video, meetingId?` → `call, iceServers, mySessionId` (joins the call if one is going) |
| `POST /calls/{id}/join` · `/decline` · `/leave` · `/ring` | `ring` rings people in the chat who aren't in the call |
| `GET /calls?before=&limit=` · `DELETE /calls` · `GET /calls/ice` | your call history · clear it · STUN/TURN servers |
| `GET`/`POST /meetings` · `PUT /meetings/{id}` · `GET /meetings/code/{code}` | `conversationId, startsAt, durationMinutes` · `startsAt?, durationMinutes?, canceled?` |
| `GET /voicemail` · `PUT /voicemail/{id}/heard` · `DELETE /voicemail/{id}` | |

Calls ring for 45 seconds, then count as missed. Calls have up to 8 people and groups up to 50.

### Live connection

`GET /api/v1/live` as a WebSocket with the same `Authorization` header. The server sends JSON messages
`{"type": …, …}`: `hello`, `message`, `message.edited`, `message.deleted`, `read`, `typing`, `presence`, `contact`,
`conversation` (fetch it again), `call.ring`, `call.update`, `signal`, `meeting`, `voicemail`, `error`. The app sends
`typing` (`conversationId`), `signal` (`callId, to` = a session id in the call, `data` = an SDP description or ICE
candidate), `idle` (`idle`: automatic away) and `ping`. Close code 4401 means the device was signed out.
Ten failed sign-ins (or recoveries) for a name or address in 15 minutes lock it for 15 minutes.

## Syncing

- Each account has a counter. Every accepted change gets the next number (`seq`); records keep their latest.
- `modified` is the record's last edit time in Unix milliseconds, set by the device that made the edit.
- **Push.** A change is accepted unless the server's copy has a later `modified`; then it's `stale` and the result
  carries the server copy's `seq`. A device that gets `stale` lowers its "last seen" number below that `seq` so its
  next pull fetches the newer copy.
- **Pull.** Devices ask for everything after the last `seq` they saw, page by page while `more` is true, and
  apply each record unless they've changed it since and their edit is newer (it is sent next time).
- **Deletes** are pushed with `deleted: true` and no payload, stamped later than the last version the device had,
  and kept on the server so devices that were away still see them.
- A device remembers, for each record, the edit time the server last had. A record whose edit time differs, or that
  has disappeared, is a local change to send. Records arriving from the server are recorded the same way, so they
  aren't sent back.

### Collections

The record sync above is kept for settings shared between a person's devices. Collection names are lowercase
letters, digits and dashes (up to 40 characters); ids are letters, digits, `.`, `-`, `_` and `/` (up to 200, no
`..`). Clients ignore collections they don't know. RingHawk 0.2.0 doesn't sync any records yet; chats, contacts and
calls use the calls above.
