# Roadmap

What RaindropServer does today, what it does not do yet, and what it will not do. This page covers the server
only. The other projects keep their own lists, and a feature usually needs all of them to be useful end to end:

- [RaindropCrypto roadmap](../../RaindropCrypto/docs/roadmap.md), for the Rust end-to-end encryption core
- [RaindropClient roadmap](../../RaindropClient/docs/roadmap.md), for the Flutter app

When something here ships, move it from [Not implemented yet](#not-implemented-yet) into
[Implemented](#implemented) in the same change that ships it, and update the page it points at.

## Contents

- [Implemented](#implemented)
  - [Accounts and sign-in](#accounts-and-sign-in)
  - [Members and moderation](#members-and-moderation)
  - [Channels and messages](#channels-and-messages)
  - [Voice and video](#voice-and-video)
  - [End-to-end encryption](#end-to-end-encryption)
  - [Events and notifications](#events-and-notifications)
  - [Protocol, storage and transport](#protocol-storage-and-transport)
  - [Running a server](#running-a-server)
- [Not implemented yet](#not-implemented-yet)
  - [Chat](#chat)
  - [Voice](#voice)
  - [Protocol and storage](#protocol-and-storage)
  - [Operations](#operations)
- [Deliberately not planned](#deliberately-not-planned)

## Implemented

### Accounts and sign-in

| Area | What works | Doc |
|---|---|---|
| Accounts | Sign-in, logout, sessions, username changes and availability, user lookup, leaving and returning, cleanup of accounts that left | [Users](users.md) |
| Device-key sign-in | `BeginAuth` and `CompleteAuth`, the only way to sign in | [Users](users.md#signing-in-with-a-device-key) |
| Identity vault | Sealed root and vault storage with anonymous lookup by recovery id | [E2EE](e2ee.md#identity-vault-authenticator-and-pairing) |
| Authenticator | A TOTP authenticator, required of a device new to an account | [E2EE](e2ee.md#identity-vault-authenticator-and-pairing) |
| Pairing relay | An anonymous relay for pairing a device that has no account | [E2EE](e2ee.md#identity-vault-authenticator-and-pairing) |
| Recovery wait and claim codes | Ways back in without the authenticator, or with nothing left | [E2EE](e2ee.md#recovering-without-the-authenticator) |
| Replacing an identity | For a device stolen while unlocked (`identity.replacement.v1`) | [E2EE](e2ee.md#replacing-the-identity) |

**Accounts.** Signing in with a device key registers the account or restores it. Leaving needs a device-bound
session. An erased account keeps its identity key and loses its roles, so its id cannot be taken over.

**Device-key sign-in.** A device signs a one-time challenge bound to this server's identity key and gets a session
already bound to it. The same calls register accounts and new devices of an existing identity. The password
calls, the per-server key backup, the device-link relay and `ResetIdentity` are gone. The PBKDF2 hasher stays
only for the dashboard's sign-in.

**Vault, authenticator and recovery.**

- The authenticator has one-time backup codes and a lockout.
- A device that holds the identity key gets in without an authenticator code after a wait (a week by default,
  `users.recoveryWaitDays`). The account's devices are told about it and can cancel it.
- The owner's `reclaim` command makes a claim code. With it, a new identity takes over an account whose holder
  lost everything.
- Calls without a session are limited per address, and an IPv6 caller is counted by its /64.
- The client uses all of this. The store tests run on SQLite, PostgreSQL and SQL Server in CI.

**Replacing an identity.** An account sets a recovery authority once, and can rotate it to new words with the
current words' signature and a code. `CompleteAuth` with `identity_replacement` puts a new identity in the old
one's place when the authority signed it. It also needs an authenticator code if the account has, or recently
had, an authenticator. The old devices, vault and authenticators go in one transaction (migration 0011). A lock
on the account stops a request the thief had under way from landing afterwards, and contacts are told why the
key changed. The client uses it, and the store test runs on all three databases in CI. Known limits:

- What the thief already holds stays readable.
- Until an account has an authority, a thief could set one first.
- The thief can leave the server or erase the account before being shut out.
- Only the oldest five authenticator changes in 30 days are kept.

### Members and moderation

| Area | What works | Doc |
|---|---|---|
| Roster | Members with presence, broadcast as it changes | [Members](members.md) |
| Roles | Role CRUD, assignment, the 17-permission catalogue, built-in `everyone` and `owner`, permission rollouts, the in-memory permission cache | [Roles & permissions](roles-and-permissions.md) |
| Kick, ban and invites | Removing members, invite codes and an invite-only mode | [Members](members.md#removing-members-kick-and-ban) |
| Member profiles | `SetProfile` and `GetProfiles` (`members.profiles.v1`): a picture and an "about" line | [Members](members.md#profiles) |
| Report moderation | `ListReports`, `ResolveReport` and `message.report_updated` (`moderation.reports.v1`) | [Messages](messages.md#reporting-an-encrypted-message) |
| Reported files | Administrators open a reported message's files (`moderation.report_files.v1`) | [Messages](messages.md#reporting-an-encrypted-message) |

**Presence.** A member is online while a visible event stream is open, and offline a minute after its heartbeats
stop.

**Kick, ban and invites.** Removal is server-wide and needs `kick_members` or `ban_members`. A kick lasts up to
`users.maximumKickDays`, and a ban lasts until it is lifted. Both end the member's streams
(`removed_from_server`) and have them committed out of every channel's group. Invite codes need `create_invites`,
and `users.registration` turns on the invite-only mode. All of it sits behind an `IAdmissionPolicy` seam, with
console commands and a dashboard card. Known limit: someone banned can make a new identity, which on an
invite-only server needs a new invite.

**Member profiles.** A profile is sealed on the member's device under a key the server never has, and stored as
one blob of up to 64 KiB (`raindrop_member_profiles`). Every member is told when one changes
(`member.profile`). Known limits: there is no key rotation, so someone who once read a message from a member can
keep seeing their profile changes, even after a block; and profiles are per server.

**Reports.** `ListReports` is paged and filtered by status. Administrators review reports in the client and on
the owner dashboard's Reports page, and the console has `report-resolve` and `report-dismiss`. When the
reporter's app revealed the keys of a reported message's files, administrators can open those files in the
client until a week after the report closes.

### Channels and messages

| Area | What works | Doc |
|---|---|---|
| Channels | Text and voice channels, create, rename and delete, `IChannelModule` dispatch, name policy | [Channels](channels.md) |
| Order, categories and topics | An order the server keeps, up to 50 categories, and a topic of up to 1024 characters per channel (`channels.layout.v1`), all changed with `rename_channels` | [Channels](channels.md#order-categories-and-topics) |
| Direct messages | A private text channel per pair of members (`channels.direct.v1`) | [Channels](channels.md#direct-messages) |
| Messages | Send, history paging by cursor, deletion with tombstones, moderator deletion, archived copies | [Messages](messages.md) |
| Encrypted messages | `SendEncryptedMessage` for MLS ciphertext, and a report path that proves a reported message's text with the author's attestation | [Messages](messages.md#reporting-an-encrypted-message) |
| Edits, reactions and replies | `SendMessageUpdate`, `DeleteMessageUpdate` and `ListMessageUpdates` (`messages.updates.v1`) | [Messages](messages.md#edits-reactions-and-replies) |
| Pinned messages | `PinMessage`, `UnpinMessage` and `ListPins` (`messages.pins.v1`) | [Messages](messages.md#pinned-messages) |
| Disappearing messages | `SetDisappearingMessages` (`messages.disappearing.v1`): after a day, a week or four weeks | [Messages](messages.md#disappearing-messages) |
| Typing and mentions | `NotifyTyping` and the `typing` event (`typing.v1`) | [Messages](messages.md#typing) |
| Attachments | Streamed, resumable uploads and downloads, owner-set size and type rules, local-folder storage, orphan cleanup, encrypted thumbnails, cancel | [Attachments](attachments.md) |

**Direct messages.** Not even the owner can see a direct channel. Members can block each other, the owner has a
switch (`channels.allowDirectMessages`), and a push for one says `direct`.

**Edits, reactions and replies.** Edits and reactions are encrypted updates. The server stores them apart from
messages, cannot tell the two kinds apart, and limits how many a message can have. A reply is an ordinary
message with its target inside the encryption. History pages are also cut by size.

**Pinned messages.** A moderator (`manage_messages`) pins up to 50 messages per channel. The server sees which
message is pinned and never what it says. Deleting a message unpins it.

**Disappearing messages.** The timer is per text or direct channel, set with `manage_messages` or by either
member of a direct channel. Each message sent afterwards carries its own `expires_at`. A sweep every 30 seconds
removes expired messages with their updates, files and pins, tombstones included, and clients erase their copies
by their own clock. Plaintext is refused while a timer is on, and reports are kept. Known limit: members can
still copy or screenshot.

**Typing and mentions.** A typing notice goes to the others who can see the channel. Nothing is stored, and at
most one per member per second is passed on. Mentions are inside the encrypted payload, and the server learns
nothing of them.

### Voice and video

| Area | What works | Doc |
|---|---|---|
| Voice | Group calls on a LiveKit sidecar: join and leave, mute and deafen, server-wide mute for everyone, the signalling relay, permission watching, startup and shutdown reconciliation, SFrame-encrypted media (`e2ee.voice.v1`) | [Voice](voice.md) |
| Camera video | The `video` permission, camera self-state, a per-call cap on simultaneous cameras enforced at the media server, and the publishing grant that follows it (`voice.video.v1`) | [Voice](voice.md#camera-video) |
| Screen sharing | The `screen_share` permission, screen or window share self-state, a window's own sound that follows the right to speak, a per-call cap on simultaneous shares, and the grant that follows it (`voice.screen.v1`) | [Voice](voice.md#screen-sharing) |

### End-to-end encryption

| Area | What works | Doc |
|---|---|---|
| Identity | Identity keys, device certificates, device listing and revocation, session binding (`e2ee.devices.v1`) | [E2EE](e2ee.md) |
| Delivery | The MLS delivery service: groups, one commit per epoch, group info, key packages, Welcomes, roster, sync (`e2ee.delivery.v1`) | [E2EE](e2ee.md#the-delivery-service) |
| Group reset | Replacing a group nobody can process, and banning a device or account from a group (`e2ee.group-reset.v1`) | [E2EE](e2ee.md#recovering-a-broken-group) |

Encrypted text messages and calls work all the way through to users. The client drives each channel's MLS group
through this delivery service. See
[RaindropClient's messages page](../../RaindropClient/docs/messages-chat.md#end-to-end-encryption).

### Events and notifications

| Area | What works | Doc |
|---|---|---|
| Push | The bidirectional `EventService.Connect` stream with every event a member may see, heartbeats, resubscribe, plugin events, and publisher, transport and handler seams | [Events](events.md) |
| Notifications | Read markers and unread state per account, mutes of a channel or the server, encrypted pushes to phones (`notifications.v1`) | [Notifications](notifications.md) |
| Reading around a message | History around a message and forwards (`history.around.v1`) | [Messages](messages.md#reading-around-a-message-and-forwards) |
| Push gateway | `PushGateway`, run by the owner on their own domain: registers device tokens, forwards pushes to APNs and FCM, stores nothing | [Push gateway](push-gateway.md) |

Notifications are the owner's switch, off by default (`notifications.enabled`), and `deploy.sh` asks about it.
Read markers and mutes are synced to every device of the account through the event stream. Pushes go through a
push gateway to phones with no open stream. A client can hide an event stream from presence.

### Protocol, storage and transport

| Area | What works | Doc |
|---|---|---|
| API | Every client call over gRPC (`raindrop.v1`, defined in RaindropProto): sessions resolved in an interceptor, error statuses with `ErrorInfo` reasons, streamed uploads and downloads | [gRPC services](grpc-services.md) |
| Rate limits | Per account for signed-in calls, per address for calls without a session and for the dashboard's sign-in | [gRPC services](grpc-services.md#rate-limits) |
| Wire format | Protobuf only; the LiveKit room API is binary Twirp too | [Wire format](wire-formats.md) |
| Transport | TLS always (no plain-HTTP mode), self-signed by default, fingerprint pinning, a P-256 server identity key | [Transport security](transport-security.md) |
| Databases | SQLite, PostgreSQL and SQL Server as separately loaded driver assemblies, schema creation on startup | [Database modules](database-modules.md) |
| Schema migrations | Numbered migrations on top of a frozen baseline | [Database modules](database-modules.md#schema-migrations) |

**Schema migrations.** `EnsureSchemaAsync` is the baseline. Each migration after it runs in its own transaction
and is recorded in a ledger table. The server refuses to start on a database newer than the build, and
`ServerCli migrate --script` prints pending SQL. The migrations so far:

| Number | Changes |
|---|---|
| 1, 2 | the ban and invite tables |
| 3 | clears the old password hashes and key backups; cannot be reversed |
| 4 to 9 | message updates, pins, channel layout, direct messages, profiles, disappearing messages |
| 10 | report status |
| 11 | identity replacement |
| 12 | reported files |

### Running a server

| Area | What works | Doc |
|---|---|---|
| Hosting | ASP.NET Core on Kestrel hosted in-process by a console app, the owner console, bounded shutdown | [Architecture](architecture-overview.md) |
| Configuration | `raindrop.json`, `RAINDROP_*` overrides, startup checks, the owner console | [Configuration](configuration.md) |
| Owner dashboard | A web page on its own port, for private networks only, with its own username and password | [Owner dashboard](dashboard.md) |
| Deployment | Docker image, Compose stack with Postgres or SQL Server and LiveKit, `deploy.sh` over SSH | [Local development & Docker](local-development-and-docker.md), [Deployment](deployment.md) |
| CI | Build and test on every push to `main` and `internal`, self-contained packages for Linux, macOS and Windows on a release or beta tag | [CI & releases](ci-and-releases.md) |

**Owner dashboard.** It shows server status, process and machine resource use (or the container's own, inside
Docker), connected clients, accounts, storage and an hour of charts. The owner can recover a member's account with
a claim code, manage roles, remove members, make invites and review reports. It has been checked on macOS and in
tests, and not yet run inside Docker or on Windows.

**Deployment.** `deploy.sh` makes backups, can roll back, remembers its target (`deploy.local.env`), has a server
setup step, and runs `ServerCli check` before it swaps the running server.

## Not implemented yet

### Chat

- **Threads.** They exist neither in the schema nor in the API.
- **Server-side search.** The server cannot read encrypted messages, so it will not search them. The client
  searches on the device, over the messages it has decrypted. See
  [RaindropClient's messages page](../../RaindropClient/docs/messages-chat.md#searching).
- **Per-channel permission overrides.** Permissions are resolved server-wide. `RolePermissionResolver` is the
  single seam where overrides would go, and nothing outside it would change. Direct channels are the one
  exception, answered in the resolver before any role. See
  [Roles & permissions](roles-and-permissions.md).

### Voice

- **Voice transports other than LiveKit.** `IVoiceTransport` is the seam, and LiveKit is the only
  implementation. Without one registered, voice channels report themselves unavailable.

### Protocol and storage

- **Event replay or resume.** A client that reconnects gets `ready` and re-reads state. Nothing is replayed from
  a cursor. See [Events](events.md).
- **`EventOptions` in `raindrop.json`.** They are passed as `configureEvents`, in code only.
- **Attachment storage other than a local folder.** `IAttachmentStorage` is the seam, and object storage would be
  a new implementation.

### Operations

- **Metrics export and a health check.** The [owner dashboard](dashboard.md) shows the server's status and
  resource use to a person, but there is nothing for a monitoring system to scrape, and no history past the last
  hour. A reverse proxy cannot add them, since it has to pass TLS through untouched. `ServerCli probe` is the
  nearest thing to a health check, and a gRPC health service (`grpc.health.v1`) would be the natural one.
- **Automated backups.** `deploy.sh` takes a snapshot before a deploy. Scheduled backups are the owner's job. See
  [Deployment](deployment.md).

## Deliberately not planned

- **Federation, a central directory, or any cross-server identity.** Each server is independent, a client holds a
  separate GUID per server, and nothing in the codebase may assume another server exists. See
  [Architecture overview](architecture-overview.md#the-decentralisation-principle).
- **Server-readable message content as the default.** New message features are expected to work with ciphertext
  the server cannot read. The report flow is the model for anything moderation needs.
- **Message text in notifications.** A push or a notification says who wrote where, and never what. The server
  cannot read an encrypted message, and a push passes through Apple or Google. This is a product decision. See
  [Notifications](notifications.md).
