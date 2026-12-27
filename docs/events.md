# Events (push)

The server pushes changes to connected clients as they happen, over one bidirectional gRPC stream,
`raindrop.v1.EventService/Connect`. While it is open a client does not need to poll: a new message, a
renamed channel or a member coming online reaches everyone allowed to see it within the call that caused
it.

- Transport-independent code: [`RaindropServer/Events/`](../RaindropServer/Events/).
- gRPC transport: [`RaindropServer.Grpc/Events/`](../RaindropServer.Grpc/Events/), with the service in
  [`EventGrpcService`](../RaindropServer.Grpc/Services/EventGrpcService.cs).
- Messages: RaindropProto's [`events.proto`](../../RaindropProto/raindrop/v1/events.proto).

## Contents

- [The model](#the-model)
- [Connecting](#connecting)
  - [What the client sends](#what-the-client-sends)
  - [Recommended client sequence](#recommended-client-sequence)
- [Events](#events)
  - [Connection](#connection)
  - [Messages](#messages)
  - [Reports](#reports)
  - [Channels](#channels)
  - [Members and roles](#members-and-roles)
  - [Voice](#voice)
  - [End-to-end encryption](#end-to-end-encryption)
  - [Notifications](#notifications)
  - [Plugins](#plugins)
  - [Rules for clients](#rules-for-clients)
- [How a stream ends](#how-a-stream-ends)
- [Heartbeats, sessions and presence](#heartbeats-sessions-and-presence)
  - [Heartbeats](#heartbeats)
  - [Hidden streams](#hidden-streams)
  - [Sessions](#sessions)
- [Architecture, and the seams for plugins](#architecture-and-the-seams-for-plugins)
  - [Publishing your own event](#publishing-your-own-event)
  - [Reacting to events in-process](#reacting-to-events-in-process)
  - [Adding a transport](#adding-a-transport)
  - [Guarantees the hub keeps](#guarantees-the-hub-keeps)
- [Options](#options)
- [What it does not do (yet)](#what-it-does-not-do-yet)
- [Related](#related)

## The model

Events are **notifications, not a source of truth**. Every event carries the full current state of what it
is about: the whole message, the tombstone, the channel as *you* see it. A client merges it by id, exactly
as it would a page it fetched.

Nothing is replayed. A client that was disconnected catches up by re-reading after it reconnects. The
server therefore keeps no record of who has seen what, and a missed or duplicated event can leave a client
briefly stale but never wrong.

## Connecting

```
rpc Connect(stream ConnectRequest) returns (stream ConnectResponse);
authorization: Bearer <token>
```

Authentication uses the same `authorization` metadata as every other call. A missing or invalid token fails
the call with `UNAUTHENTICATED` (`missing_token` / `invalid_session`) before anything is sent. The stream
rides the HTTP/2 connection the client already has open for its calls.

### What the client sends

`ConnectRequest` is a `oneof`:

| Frame | Meaning |
|---|---|
| `Heartbeat` | "Still here". Send one every `ready.heartbeat_interval` (20 s by default) |
| `Resubscribe` | Asks for a fresh `ready` on the same stream, for example after the app was suspended, so the client re-reads without reconnecting |
| `SetPresence` | `visible`: whether this stream makes the member online. See [Hidden streams](#hidden-streams) |

`Resubscribe` and `SetPresence` also count as heartbeats. A request header, `raindrop-presence: hidden`,
opens the stream hidden from the start.

A frame with no case set is a client bug, and ends the stream with `invalid_frame`. Ordinary actions
(sending a message, committing, joining a call) are **not** sent here. They stay unary calls, where every
action has its own status and retry.

### Recommended client sequence

1. Open the stream, and start the heartbeat timer.
2. Wait for `ready`. It is always the first event.
3. *Then* re-read what the screen shows (channel list, roster, the newest page of the open channel), and
   merge it with anything that has arrived on the stream since. Reading after `ready` and not before is what
   guarantees there is no gap: anything that changes after the read arrives as an event.
4. When the stream ends, act on its reason (see [How a stream ends](#how-a-stream-ends)): reconnect with
   backoff and go back to step 2, or log in first after `session_ended`.

## Events

Each `ConnectResponse` holds one `ServerEvent`, whose `oneof` says which change it is. A client too old to
know a case ignores it. Inside the server, events travel by name (`message.created` and so on), which is how
a plugin adds its own. `ProtobufEventEncoder` maps each built-in name to its case.

The tables give the case, the name inside the server, what it carries and who gets it. "Channel viewers"
are the members who can see the channel.

### Connection

| Case | Name | Carries | Sent to |
|---|---|---|---|
| `ready` | `ready` | `ReadyEvent`: user id, protocol version, heartbeat interval | The new connection, first; again after a `Resubscribe` |

### Messages

See [Messages](messages.md).

| Case | Name | Carries | Sent to |
|---|---|---|---|
| `message_created` | `message.created` | `ChannelMessage`, as in history, with `attachments` when it carries [files](attachments.md) | Channel viewers |
| `message_deleted` | `message.deleted` | `ChannelMessage`: the tombstone, no content, `deleted` | Channel viewers |
| `message_updated` | `message.updated` | `MessageUpdate`: an [edit or a reaction](messages.md#edits-reactions-and-replies), its ciphertext, sender and time | Channel viewers |
| `message_update_removed` | `message.update_removed` | `MessageUpdateRemovedEvent`: channel, message and update ids | Channel viewers |
| `typing` | `typing` | `TypingEvent`: channel and user id. Somebody is [writing](messages.md#typing); nothing is stored | Channel viewers, except the writer |
| `pins_updated` | `pins.updated` | `PinsEvent`: channel id and all of its [`MessagePin`s](messages.md#pinned-messages), most recently pinned first | Channel viewers |

The server cannot tell whether a `message_updated` is an edit or a reaction. It is not a message: it makes
nothing unread and sends no push.

`pins_updated` is also sent when a pinned message is deleted or
[disappears](messages.md#disappearing-messages). A disappearing message sends no event of its own.

### Reports

See [Reporting an encrypted message](messages.md#reporting-an-encrypted-message). Both go to members with
`administrator`, whatever channel the report is from.

| Case | Name | Carries |
|---|---|---|
| `message_reported` | `message.reported` | `MessageReport`: an encrypted message a member reported, its text proven by the author's attestation, with the keys of its files if the reporter revealed them |
| `message_report_updated` | `message.report_updated` | `MessageReport`, after `ResolveReport` changed its status or note. Not sent when both were already the same |

### Channels

See [Channels](channels.md). `your_permissions` is always the **recipient's own**.

| Case | Name | Carries | Sent to |
|---|---|---|---|
| `channel_created` | `channel.created` | `Channel`, with `your_permissions` | Channel viewers |
| `channel_renamed` | `channel.renamed` | `Channel`, with `your_permissions` | Channel viewers |
| `channel_updated` | `channel.updated` | `Channel`, with `your_permissions`, after a change listed below | Channel viewers |
| `channel_layout` | `channel.layout` | `ChannelLayout`: every category, and where each channel the recipient can see sits | Everyone, each with the channels they can see |
| `channel_deleted` | `channel.deleted` | `ChannelDeletedEvent` | Members who could see it |

`channel_updated` is sent when a channel's [topic](channels.md#order-categories-and-topics) or
[disappearing-messages timer](messages.md#disappearing-messages) changes, and to the two members of a direct
channel when one [blocks](channels.md#blocking) or unblocks the other. `channel_layout` is sent whenever
channels or categories are moved, added, renamed or removed.

### Members and roles

See [Members](members.md) and [Roles & permissions](roles-and-permissions.md). All of these go to everyone.

| Case | Name | Carries |
|---|---|---|
| `member_joined` | `member.joined` | `MemberEvent`: registered or rejoined |
| `member_renamed` | `member.renamed` | `MemberEvent` |
| `member_left` | `member.left` | `MemberEvent`, with a `reason`; no username once erased |
| `member_presence` | `member.presence` | `MemberPresenceEvent`: `PRESENCE_ONLINE` / `PRESENCE_OFFLINE` |
| `member_roles` | `member.roles` | `MemberRolesEvent` |
| `member_profile` | `member.profile` | `MemberProfileEvent`: user id and `updated_at`, which is absent when the profile was removed. Fetch it again with `GetProfiles` ([Members](members.md#profiles)) |
| `role_created` | `role.created` | `Role` |
| `role_updated` | `role.updated` | `Role` |
| `role_deleted` | `role.deleted` | `RoleDeletedEvent` |

The `reason` of `member_left` is `left`, or `kicked` or `banned` when a moderator
[removed the member](members.md#removing-members-kick-and-ban). It is an open string, and absent from an
older server, which means `left`.

### Voice

See [Voice](voice.md#voice-api). Both go to channel viewers and to the member they are about.

| Case | Name | Carries |
|---|---|---|
| `voice_state` | `voice.state` | `VoiceParticipant`: somebody joined a call, or their state in it changed. Merge on `(channel_id, user_id)` |
| `voice_left` | `voice.left` | `VoiceLeftEvent`; its `reason` is an open string |

### End-to-end encryption

See [E2EE](e2ee.md#events) and [the delivery service](e2ee.md#the-delivery-service). "Group members" are the
members allowed in the channel's group.

| Case | Name | Carries | Sent to |
|---|---|---|---|
| `device_added` | `e2ee.device.added` | `DeviceEvent` | Everyone |
| `device_revoked` | `e2ee.device.revoked` | `DeviceEvent` | Everyone |
| `identity_reset` | `e2ee.identity.reset` | `IdentityResetEvent`: that member's safety number changed, and why | Everyone |
| `recovery_changed` | `e2ee.recovery.changed` | `RecoveryChangedEvent`: every device now waiting to be let in [without an authenticator code](e2ee.md#recovering-without-the-authenticator) | The member's own streams |
| `handshake` | `e2ee.handshake` | `HandshakeEvent`: an accepted MLS commit | Group members |
| `welcome` | `e2ee.welcome` | `WelcomeEvent`: a Welcome waits in `DeliveryService.ListWelcomes` | The recipient |
| `group_reconcile` | `e2ee.group.reconcile` | `GroupReconcileEvent`: compare the group with its roster | Group members |
| `group_reset` | `e2ee.group.reset` | `GroupResetEvent`: the group started a [new generation](e2ee.md#recovering-a-broken-group); drop the old one and join this one | Group members |
| `key_packages_low` | `e2ee.keypackages.low` | `KeyPackagesLowEvent` | The device's owner |

The `reason` of `identity_reset` is `claimed` (through a code from the server's owner) or `recovery_words`
(the person replaced it themselves).

### Notifications

See [Notifications](notifications.md). Both go to the member's own streams and nobody else.

| Case | Name | Carries |
|---|---|---|
| `read_markers_updated` | `notifications.read_markers` | `ReadMarkersEvent`: one or more of the member's read markers, as they now are |
| `mute_updated` | `notifications.mute` | `MuteEvent`: the member's mute on a channel or the server was set or cleared |

### Plugins

| Case | Name | Carries | Sent to |
|---|---|---|---|
| `plugin` | Any other name | `PluginEvent`: the plugin's type name and its own protobuf message as `data` | Whoever the plugin's audience says |

### Rules for clients

- **The resolver that checks every call also decides who hears what.** A channel you cannot see produces no
  events at all. That includes `channel_deleted`, which would otherwise give away that it existed.
- **Voice events reach the member they are about, even when they can no longer see the channel.** Somebody
  removed from a call for losing `view_channel` has to hear why.
- **Role events can change what you may do.** After any `role_*` event, or a `member_roles` about yourself,
  re-read `ListChannels` (a channel may have appeared or gone) and `GetMyRoles`. The server does not try to
  work out which channels became visible to whom, since that would mean asking the resolver again for every
  member on every role edit.
- **`member_presence` is a state, not a transition.** It is sent whenever a member's first visible stream
  opens or last one closes, and after every session change. Treat it as "set", never as "toggle".
- **Order is per connection, not global.** Events from two calls running at once can arrive in either order.
  Every payload carries full state and deletes are tombstones, so merging by id and keeping the most-deleted
  version is always correct.
- **You receive your own actions too.** A client that posts a message gets `message_created` for it, possibly
  before the call returns. Both carry the same `message_id`, so merging by id shows it once.

## How a stream ends

While the server runs, the stream ends only with a status. Its `ErrorInfo.reason` says what to do (see
[gRPC services](grpc-services.md#errors)):

| Reason | Status | Means | Client should |
|---|---|---|---|
| `session_ended` | `UNAUTHENTICATED` | Logged out, left, or lapsed | Log in, then reconnect |
| `too_slow` | `RESOURCE_EXHAUSTED` | More than `MaximumPendingEvents` queued for it | Reconnect and re-read |
| `server_stopping` | `UNAVAILABLE` | The server is shutting down | Reconnect with backoff |
| `connection_lost` | `UNAVAILABLE` | No heartbeat for `HeartbeatTimeout`, or the connection broke | Reconnect with backoff |
| `removed_from_server` | `PERMISSION_DENIED` | The member was kicked or banned (`EventCloseReason.Removed`, via `IEventConnectionRegistry.CloseUser`) | Not reconnect: signing in again fails with `banned` until the removal is over |
| `invalid_frame` | `INVALID_ARGUMENT` | The client sent a frame with no known case | Fix the client |

A client ending its own half of the stream is a normal close, so the server ends the call with OK.
`GrpcEventConnection.Ending` maps the transport-independent `EventCloseReason` to these statuses.

## Heartbeats, sessions and presence

### Heartbeats

A member is online exactly while they have a *visible* stream open (`StreamPresenceTracker`, see
[Members](members.md)). A stream whose client stops heartbeating, because a laptop was closed or an app
killed, is ended as `connection_lost` once `HeartbeatTimeout` passes (60 s by default). The member then reads
as offline about a minute later, and not only when their session finally lapses.

The registry tells every `IEventStreamListener` when a member's first visible stream opens and when their
last one closes or is hidden, and `PresenceBroadcaster` announces it.

### Hidden streams

A client that notifies keeps a stream open to every server it is signed in to, not only the one on screen.
It opens those streams hidden (`raindrop-presence: hidden`), and they count for nothing in presence. It
sends `SetPresence{visible: true}` on the server the person is looking at, and `false` when they leave it.

The server honours the header whether or not its owner has [notifications](notifications.md#the-owners-switch)
on. Only a server from before `notifications.v1` existed ignores it.

`IEventConnection.Visible` says which kind a connection is. `GrpcEventConnection` flips it and tells the
registry through `IEventConnectionRegistry.VisibilityChanged`, which `EventHub` turns into the same
online/offline change that opening or closing a stream makes.

In every other way a hidden stream is an ordinary one:

- It receives every event and keeps its session alive.
- It stops a push, because a device with any stream open (`HasDeviceConnection`) hears about messages itself.
- The [owner dashboard](dashboard.md) counts it, as it counts every connection.

### Sessions

**An open stream keeps its session alive.** Sessions lapse after `SessionIdleTimeout` without a call. A
client with a stream open is plainly still there, so the registry renews each open connection's session every
`SessionRenewalInterval` (5 minutes, capped at half the idle timeout). The heartbeat timeout cuts off dead
streams, so only live clients are renewed.

**A revoked session stops hearing anything at once.** `UserService` tells every `ISessionListener` when a
member's sessions change, and the hub ends the streams whose tokens are gone. As a second line of defence,
every publish checks `ISessionStore.IsActive` before delivering anything. That check does not slide the
session, so a busy server cannot keep an abandoned session alive just by talking to it.

**Leaving closes everything**, since leaving revokes every session.

## Architecture, and the seams for plugins

The event system is a set of replaceable pieces, because a plugin SDK will expose the same seams. Each is a
separate DI registration, all `TryAdd*`, so registering your own first wins.

```
 UserService ─┐                                    ┌─► IEventConnection (gRPC stream) ─► client
 ChannelService ├─► IEventPublisher ─► EventHub ───┼─► IEventConnection (gRPC stream) ─► client
 TextChannelService   (any plugin too)     │       └─► IEventConnection (your transport)
 RoleService ─┘                            │
 PresenceBroadcaster ─┘                    └─► IServerEventHandler<T> (in-process: plugins)
```

| Seam | What it is | Default | Replace or add it to… |
|---|---|---|---|
| [`IEventPublisher`](../RaindropServer/Events/IEventPublisher.cs) | How anything announces a change | `EventHub` | Relay events through something shared, if a server is ever more than one process |
| [`IEventConnectionRegistry`](../RaindropServer/Events/IEventConnection.cs) | Where transports hand their connections; also answers who is connected, and re-sends `ready` | `EventHub` | Hold connections elsewhere |
| [`IEventConnection`](../RaindropServer/Events/IEventConnection.cs) | One listening client, whatever carries it | `GrpcEventConnection` | Add a transport, such as a push gateway, without touching publishers |
| [`IEventEncoder`](../RaindropServer/Events/IEventConnection.cs) | Turns an event into a transport's frame; connections sharing an encoder share each frame | `ProtobufEventEncoder` | Encode for your own transport |
| [`IServerEventHandler<T>`](../RaindropServer/Events/IServerEventHandler.cs) | Server code reacting to events | None | React in-process: a bot, an audit log, a webhook relay |
| [`IEventStreamListener`](../RaindropServer/Events/IEventConnection.cs) | Told when a member's first visible stream opens or last one closes or is hidden | `PresenceBroadcaster` | Follow who is listening for anything else |
| [`EventAudience`](../RaindropServer/Events/IEventPublisher.cs) | Who may hear one event | Everyone | Use `ChannelService.AudienceFor(channel)`, `EventAudiences.Only(...)`, or your own |
| [`ISessionListener`](../RaindropServer/Users/ISessionListener.cs) | Told when a member's sessions change | `EventHub`, `PresenceBroadcaster` | Follow logins for anything else |
| [`IMessageDeletionListener`](../RaindropServer/Channels/Text/IMessageDeletionListener.cs) | Told, *before* the text is destroyed, that a message or a whole channel's messages are being deleted | `ArchivingMessageDeletionListener`, among others | Forward or preserve deleted messages elsewhere |

`IMessageDeletionListener` is not an event. It runs before the delete, and a listener that throws **stops**
it. See [Messages](messages.md#the-imessagedeletionlistener-seam).

### Publishing your own event

It takes one call. Types are open strings, and prefixing them with your plugin's name keeps them from
colliding (`polls.vote_cast`). To reach clients, the payload must be a **protobuf message**, which the plugin
defines in its own `.proto`. It travels as `PluginEvent { type, data }`, and clients without the plugin
ignore it:

```csharp
await events.PublishAsync("polls.vote_cast", new VoteCast { PollId = pollId }, channels.AudienceFor(channel));
```

A payload that is not a protobuf message still reaches in-process handlers. The stream cannot carry it, so
the encoder logs that once per type and clients do not receive it.

`PublishPerRecipientAsync` is the variant for payloads that differ per member; the channel events use it for
`your_permissions`. Its projection returns null to leave a member out.

### Reacting to events in-process

```csharp
services.AddServerEventHandler<ChannelMessage, MyBot>();

sealed class MyBot : IServerEventHandler<ChannelMessage>
{
    public Task HandleAsync(ServerEvent<ChannelMessage> e, CancellationToken ct) =>
        e.Type == ServerEventTypes.MessageCreated ? ReplyAsync(e.Data, ct) : Task.CompletedTask;
}
```

Handlers get every event of their payload type **regardless of audience**. They are server code, not a
member, so a handler that repeats what it hears to members must apply the visibility rules itself.

They run inside the publish, after clients have been queued, so the call that caused the event waits for
them. Keep them quick and queue anything slow. For per-recipient events a handler receives the version that
belongs to nobody (a `ChannelSummary` with empty `YourPermissions`).

### Adding a transport

Implement `IEventConnection` and an `IEventEncoder`:

- `Deliver` and `Close` must never block, since they run on the publishing call's thread.
- Call `IEventConnectionRegistry.Register` once the connection is open, and dispose the result when it
  closes.

The registry does the rest: it sends `ready` first, closes the connection when its session ends, keeps its
session renewed, counts it for presence, and closes it on shutdown. `GrpcEventConnection` is the reference
implementation.

### Guarantees the hub keeps

- **Publishing never fails the caller.** The change is already written when it is announced, so an audience
  check, a projection or a handler that throws is reported and stepped over.
- **Publishing never waits on a client.** Each connection has a bounded queue (`MaximumPendingEvents`). A
  full queue ends the stream as `too_slow`, so the hub neither blocks nor buffers without limit.
- **An event is encoded once per encoder**, however many connections hear it (per member, for per-recipient
  events). Every gRPC stream shares one protobuf message.
- **The publishing call's cancellation is ignored** for delivery. A caller hanging up straight after a write
  must not stop everyone else hearing about it.

Like the session store and the permission cache, the hub keeps its state in memory. That is correct because
a Raindrop server is a single process.

## Options

`EventOptions`, passed as `configureEvents` to `AddRaindropServer` (not yet read from `raindrop.json`):

| Option | Default | Meaning |
|---|---|---|
| `MaximumPendingEvents` | 256 | Queued events per connection before it ends as `too_slow` |
| `HeartbeatInterval` | 20 s | How often clients are told to heartbeat (in `ready`); short enough for proxies and NAT to keep the stream |
| `HeartbeatTimeout` | 60 s | Silence after which a stream is `connection_lost`, and its member offline |
| `SessionRenewalInterval` | 5 min | How often an open stream renews its session (capped at half the idle timeout) |

## What it does not do (yet)

- **No replay or resume.** There is no sequence number to resume from, so reconnecting means re-reading.
- **No subscription filtering.** Every connection receives every event it is allowed to see, and a client
  ignores channels it is not showing. That is fine at the size of a Raindrop server. If filtering is ever
  needed, a subscription request would go in the client half of the stream.

## Related

- The client's [Live updates doc](../../RaindropClient/docs/live-updates.md): how the Flutter client follows
  this stream (heartbeats, reconnect and backoff, re-reading after `ready`).
- [Wire format](wire-formats.md) and RaindropProto's [streams doc](../../RaindropProto/docs/streams.md).
- [Users](users.md): sessions, and `ISessionListener`.
- [Voice](voice.md): what `voice_state` / `voice_left` describe, and the in-process handler
  (`VoicePermissionWatcher`) voice itself registers.
- [Members](members.md): how presence is derived and announced.
- [Notifications](notifications.md): read markers, mutes, and the pushes sent to devices with no stream.
- [gRPC services & DI wiring](grpc-services.md#addraindropeventsconfigure): `AddRaindropEvents`.
