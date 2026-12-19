# Roadmap

What RaindropServer does today, and what it does not do yet. This file is the honest inventory for
the **server**; the other two projects keep their own, and a feature usually needs all three to be
useful end to end:

- [RaindropCrypto roadmap](../../RaindropCrypto/docs/roadmap.md) — the Rust E2EE core.
- [RaindropClient roadmap](../../RaindropClient/docs/roadmap.md) — the Flutter app.

**Keep this honest.** When something here ships, move it from *Not implemented yet* into
*Implemented* in the same change that ships it, and update the doc it points at.

## Implemented

| Area | What works | Doc |
|---|---|---|
| Hosting | ASP.NET Core on Kestrel hosted in-process by a console app, the owner console, bounded shutdown | [Architecture](architecture-overview.md) |
| Owner dashboard | A web page on its own port, for private networks only, with its own username and password: server status, process and machine resource use (or the container's own, inside Docker), connected clients, accounts, storage, an hour of charts, and recovering a member's account with a claim code. **Checked on macOS and in tests; not yet run inside Docker or on Windows** | [Owner dashboard](dashboard.md) |
| API | Every client call over gRPC (`raindrop.v1`, defined in RaindropProto): interceptor-resolved sessions, error statuses with `ErrorInfo` reasons, streamed uploads and downloads | [gRPC services](grpc-services.md) |
| Accounts | Sign-in with a device key (which registers or restores the account), logout, sessions, username changes, username availability, user lookup, leaving (from a device-bound session) and returning, retention cleanup of left accounts. No passwords: the PBKDF2 hasher stays only for the dashboard's sign-in. An erased account keeps its identity key and loses its roles, so its id cannot be taken over | [Users](users.md) |
| Roster | Members with presence (online while a visible event stream is open, offline a minute after its heartbeats stop), presence broadcast | [Members](members.md) |
| Roles | Role CRUD, assignment, the 14-permission catalogue, built-in `everyone`/`owner`, permission rollouts, the in-memory permission cache | [Roles & permissions](roles-and-permissions.md) |
| Channels | Text and voice channels, create/rename/delete, `IChannelModule` dispatch, name policy | [Channels](channels.md) |
| Messages | Send, history paging by cursor, deletion with tombstones, moderator deletion, archived copies | [Messages](messages.md) |
| Pinned messages | `PinMessage`, `UnpinMessage` and `ListPins` (capability `messages.pins.v1`): a moderator (`manage_messages`) pins up to 50 messages per channel; the server sees which message is pinned, never what it says. Deleting a message unpins it | [Messages](messages.md#pinned-messages) |
| Disappearing messages | `SetDisappearingMessages` (capability `messages.disappearing.v1`): a text or direct channel can make messages disappear after a day, a week or four weeks, set with `manage_messages` (or by either member of a direct channel). Each message sent afterwards carries its own `expires_at`; a sweep every 30 seconds removes expired ones with their updates, files and pins, tombstones included, and clients erase their copies by their own clock. Plaintext is refused while a timer is on; reports are kept. Known limit: members can still copy or screenshot | [Messages](messages.md#disappearing-messages) |
| Channel order, categories and topics | Channels in an order the server keeps, up to 50 categories, and a topic of up to 1024 characters per channel, all changed with `rename_channels` (capability `channels.layout.v1`) | [Channels](channels.md#order-categories-and-topics) |
| Edits, reactions and replies | Encrypted message updates the server stores apart from messages and cannot tell apart (`SendMessageUpdate`, `DeleteMessageUpdate`, `ListMessageUpdates`, `messages.updates.v1`), with per-message limits; replies are an ordinary message with a target inside the encryption. History pages are also cut by size | [Messages](messages.md#edits-reactions-and-replies) |
| Report moderation | `ListReports` paged and filtered by status, `ResolveReport` and `message.report_updated` (capability `moderation.reports.v1`), console `report-resolve` and `report-dismiss`; administrators review reports in the client and on the owner dashboard (Reports page) | [Messages](messages.md#reporting-an-encrypted-message) |
| Encrypted messages | `SendEncryptedMessage` for MLS ciphertext, plus the report path that proves a reported message's text with the author's attestation | [Messages](messages.md#reporting-an-encrypted-message) |
| Attachments | Streamed, resumable uploads and downloads, owner-set size/type rules, local-folder storage, orphan cleanup, encrypted thumbnails, cancel | [Attachments](attachments.md) |
| Voice | Group calls on a LiveKit sidecar, join/leave, mute/deafen, server-wide mute for everyone, the signalling relay, permission watching, startup/shutdown reconciliation, SFrame-encrypted media (`e2ee.voice.v1`) | [Voice](voice.md) |
| Camera video | The `video` permission, camera self-state, a per-call cap on simultaneous cameras enforced at the media server, and the publishing grant that follows it (`voice.video.v1`) | [Voice](voice.md#camera-video) |
| Screen sharing | The `screen_share` permission, screen/window share self-state, a window's own sound that follows the right to speak, a per-call cap on simultaneous shares, and the grant that follows it (`voice.screen.v1`) | [Voice](voice.md#screen-sharing) |
| E2EE, identity | Identity keys, device certificates, device listing/revocation, session binding (`e2ee.devices.v1`) | [E2EE](e2ee.md) |
| E2EE, delivery | The MLS delivery service: groups, one-commit-per-epoch, group info, key packages, Welcomes, roster, sync (`e2ee.delivery.v1`) | [E2EE](e2ee.md#the-delivery-service) |
| Direct messages | A private text channel per pair of members that not even the owner can see, blocking, an owner's switch (`channels.allowDirectMessages`), `direct` in pushes (`channels.direct.v1`) | [Channels](channels.md#direct-messages) |
| Push | The bidirectional `EventService.Connect` stream with every event a member may see, heartbeats, resubscribe, plugin events, publisher/transport/handler seams | [Events](events.md) |
| Notifications | Per-account read markers and unread state, mutes of a channel or the server, all synced to every device through the event stream; encrypted pushes to phones with no open stream, through a push gateway; an owner's switch, off by default (`notifications.enabled`), asked by `deploy.sh`; event streams hidden from presence; reading history around a message and forwards (`notifications.v1`, `history.around.v1`) | [Notifications](notifications.md) |
| Push gateway | `PushGateway`, run by the owner on their own domain: registers device tokens, forwards pushes to APNs and FCM, stores nothing | [Push gateway](push-gateway.md) |
| Databases | SQLite, PostgreSQL and SQL Server as separately loaded driver assemblies, schema creation on startup | [Database modules](database-modules.md) |
| Wire format | Protobuf only; the LiveKit room API is binary Twirp too | [Wire format](wire-formats.md) |
| Transport | TLS always (no plain-HTTP mode), self-signed by default, fingerprint pinning, a P-256 server identity key | [Transport security](transport-security.md) |
| Configuration | `raindrop.json`, `RAINDROP_*` overrides, startup checks, the owner console | [Configuration](configuration.md) |
| Deployment | Docker image, Compose stack with Postgres/SQL Server and LiveKit, `deploy.sh` over SSH with backups, rollback, a remembered target (`deploy.local.env`), a server setup step and a `ServerCli check` before the swap | [Local development & Docker](local-development-and-docker.md), [Deployment](deployment.md) |
| Schema migrations | A frozen baseline (`EnsureSchemaAsync`) plus numbered migrations recorded in a ledger table, each in its own transaction, a refusal to start on a database newer than the build, and `ServerCli migrate --script` to print pending SQL (migrations 1 and 2 are the ban and invite tables; 3 clears the old password hashes and key backups, and cannot be reversed; 4 to 9 are the message-update, pin, channel-layout, direct-message, profile and disappearing-message changes; 10 and 11 the report status and identity replacement) | [Database modules](database-modules.md#schema-migrations) |
| Kick, ban and invites | Server-level removal of a member (`kick_members`, `ban_members`): a kick for up to `users.maximumKickDays`, a ban until lifted, both ending the member's streams (`removed_from_server`) and committing them out of every channel's group; invite codes (`create_invites`) and an invite-only mode (`users.registration`), behind an `IAdmissionPolicy` seam; console commands and a dashboard card. Known limit: someone banned can make a new identity, which on an invite-only server needs a new invite | [Members](members.md#removing-members-kick-and-ban) |
| Member profiles | `SetProfile` and `GetProfiles` (capability `members.profiles.v1`): a picture and an "about" line, sealed on the member's device under a key the server never has, stored as one blob of up to 64 KiB (`raindrop_member_profiles`). Every member is told when one changes (`member.profile`). Known limits: no key rotation, so someone who once read a message from a member can keep seeing their profile changes, even after a block; profiles are per server | [Members](members.md#profiles) |
| Typing and mentions | `NotifyTyping` and the `typing` event (capability `typing.v1`): sent to the others who can see the channel, nothing stored, one per member per second passed on. Mentions are inside the encrypted payload and the server learns nothing of them | [Messages](messages.md#typing) |
| CI | Build + test on every push to `main` and `internal`, self-contained packages for Linux/macOS/Windows on a release or beta tag | [CI & releases](ci-and-releases.md) |
| Device-key sign-in | `BeginAuth` / `CompleteAuth`: a device signs a one-time challenge bound to this server's identity key and gets a session already bound to it; registers accounts and new devices of an existing identity. **The only way to sign in: the password calls, the per-server key backup, the device-link relay and `ResetIdentity` are gone** | [Users](users.md#signing-in-with-a-device-key) |
| Identity vault, authenticator, pairing relay | Sealed root and vault storage with anonymous lookup by recovery id; a TOTP authenticator (with one-time backup codes and a lockout) required of a device new to an account; an anonymous relay for pairing a device that has no account; a per-address limit on session-less calls (an IPv6 caller counted by its /64); a wait (a week by default, `users.recoveryWaitDays`) after which a device holding the identity key gets in without an authenticator code, which the account's devices are told about and can cancel; the owner's `reclaim` claim code, with which a new identity takes over an account whose holder lost everything. **In use by the client; checked on SQLite and PostgreSQL; the SQL Server table definitions are untested** | [E2EE](e2ee.md#identity-vault-authenticator-and-pairing) |
| Replacing an identity | For a device stolen while unlocked (capability `identity.replacement.v1`): the recovery authority an account sets once (and can rotate to new words with the current words' signature and a code), and `CompleteAuth` with `identity_replacement`, which puts a new identity in the old one's place when the authority signed it, together with an authenticator code if the account has or recently had an authenticator. The old devices, vault and authenticators go in one transaction (migration 0011); a per-account lock stops a request the thief had under way from landing afterwards; contacts are told why the key changed. In use by the client. **Run on SQLite only; the migration and store are untested on PostgreSQL and SQL Server.** Known limits: what the thief already holds stays readable; until an account has an authority a thief could set one first; the thief can leave or erase the account before being shut out; only the oldest five authenticator changes in 30 days are kept | [E2EE](e2ee.md#replacing-the-identity) |

End-to-end encrypted text messages and calls now work all the way through to users: the client drives
each channel's MLS group through this delivery service. See
[RaindropClient's messages doc](../../RaindropClient/docs/messages-chat.md#end-to-end-encryption).

## Not implemented yet

### Chat
- **Threads.** They exist neither in the schema nor in the API.
- **Server-side search.** The server cannot search encrypted messages, since it cannot read them, so it
  will not. Search is built in the client, on the device, over the messages it has decrypted; the server
  has no part in it. [RaindropClient's messages doc](../../RaindropClient/docs/messages-chat.md#searching)
- **Per-channel permission overrides.** Permissions are resolved server-wide;
  `RolePermissionResolver` is the single seam where overrides would go, and nothing outside it would
  change. Direct channels are the one case, answered in the resolver before any role.
  [Roles & permissions](roles-and-permissions.md)
- **Avatars and profiles.** A member is a username and a GUID.

### Voice
- **Voice transports other than LiveKit.** `IVoiceTransport` is the seam, and LiveKit is the only
  implementation; without one registered, voice channels report themselves unavailable.

### Moderation of encrypted content
- **Revealing a reported message's files.** A report proves the text; the attachments on a reported
  message cannot be revealed to moderators yet. [Attachments](attachments.md)

### Protocol and storage
- **Event replay / resume.** A client that reconnects gets `ready` and re-reads state; nothing is
  replayed from a cursor. [Events](events.md)
- **`EventOptions` in `raindrop.json`.** They are passed as `configureEvents` in code only.
- **Attachment storage other than a local folder.** `IAttachmentStorage` is the seam; object storage
  would be a new implementation.

### Operations
- **Metrics export and a health check.** The [owner dashboard](dashboard.md) shows the server's status
  and resource use to a person, but there is nothing for a monitoring system to scrape, and no history
  past the last hour. A reverse proxy cannot add them, since it has to pass TLS through untouched.
  `ServerCli probe` is the nearest thing to a health check; a gRPC health service (`grpc.health.v1`)
  would be the natural one. Rate limiting covers the session-less calls, the dashboard's sign-in and, per account, signed-in calls ([configuration](configuration.md#ratelimits)).
- **Automated backups.** `deploy.sh` snapshots before a deploy; scheduled backups are the owner's
  job. [Deployment](deployment.md)

## Deliberately not planned

- **Federation, a central directory, or any cross-server identity.** Raindrop is decentralised in the
  strong sense: each server is independent and nothing in the codebase may assume another server
  exists. A client holds a separate GUID per server. See
  [Architecture overview](architecture-overview.md#the-decentralisation-principle).
- **Server-readable message content as the default.** New message features are expected to work with
  ciphertext the server cannot read; the report flow is the model for anything moderation needs.
- **Message text in notifications.** A push or a notification says who wrote where, and never what: the
  server cannot read an encrypted message, and a push passes through Apple or Google. This is a
  product decision, not a gap. [Notifications](notifications.md)
