# Notifications

Each account has, on each server, a read marker per channel, some mutes and a push target per phone. The
server keeps them so that all the account's devices agree on what is unread and what is quiet, and so that
it can tell a phone about a message when no app is listening.

- Domain code: [`RaindropServer/Notifications/`](../RaindropServer/Notifications/).
- gRPC service: [`NotificationGrpcService`](../RaindropServer.Grpc/Services/NotificationGrpcService.cs).
- Wire side: RaindropProto's [notifications doc](../../RaindropProto/docs/notifications.md).
- Client side: RaindropClient's [notifications doc](../../RaindropClient/docs/notifications.md).

## Contents

- [What to know first](#what-to-know-first)
- [The owner's switch](#the-owners-switch)
- [Read markers](#read-markers)
  - [Moving a marker](#moving-a-marker)
  - [What counts as unread](#what-counts-as-unread)
- [Mutes](#mutes)
- [Phone pushes](#phone-pushes)
  - [Registering](#registering)
  - [When a push is sent](#when-a-push-is-sent)
  - [What is sent](#what-is-sent)
  - [Sending it to the gateway](#sending-it-to-the-gateway)
  - [Clearing](#clearing)
- [Cleanup](#cleanup)
- [Notification API](#notification-api)
- [What is registered](#what-is-registered)
- [Related](#related)

## What to know first

**The state lives on each server, per account.** Servers are independent, so one cannot know what an
account has read on another. The server also needs the mutes itself, to skip pushes.

**Notifications never carry message text.** Messages are end-to-end encrypted, so the server cannot read
them. A notification says who wrote, and where.

A server advertises two capabilities for this. `ServerCli` advertises `notifications.v1`
(`ServerIdentity.NotificationsCapability`) only while the owner has notifications on, and
`history.around.v1` (`ServerIdentity.HistoryAroundCapability`, see
[Messages](messages.md#reading-around-a-message-and-forwards)) always.

## The owner's switch

Whether this server keeps its members' read state and mutes, and whether anything leaves it for a push
gateway, is the owner's choice. `notifications.enabled` ([Configuration](configuration.md#notifications),
`RAINDROP_NOTIFICATIONS_ENABLED`) is **off by default**, and
[`deploy.sh`](deployment.md#the-server-setup-notifications) asks the question. While it is off:

- The server does not advertise `notifications.v1`, so a client shows no unread dots, offers no mute and
  never asks.
- `NotificationService` refuses every call with `notifications_disabled` (`UNAVAILABLE`).
- Nothing is stored or published. `OnMessageSentAsync` returns before it records or queues anything.
- The handshake carries no `push_gateway_url`, and no push is sent. `NotificationOptions.ActiveGateway` is
  null whatever `pushGatewayUrl` says, and setting that URL while notifications are off is a configuration
  warning.

At startup, [`PushGatewayStartupCheck`](../RaindropServer/Notifications/PushGatewayStartupCheck.cs) asks the
gateway's `<url>v1/health` when notifications are on with a URL. `ServerCli check` does the same.
[Configuration](configuration.md#going-and-looking) says what is a warning and what is an error.

## Read markers

A marker is a position in a channel: the `sent_at` and `message_id` of a message. Markers are compared by
time first, then by the id as text. History is paged in the same order, so a marker and a cursor never
disagree. That is also why message times are cut to the microsecond (see
[Messages](messages.md#message-times)).

### Moving a marker

Markers only move forward. `IReadMarkerStore.AdvanceAsync` leaves a marker alone when the new position is
not later, so marking an old message read after a newer one changes nothing. The answer carries the marker
as it now is.

- `MarkChannelRead` moves the marker to a message in that channel. A channel the caller cannot see is not
  found, and so is a message that is not in the channel (`message_not_found`).
- `MarkServerRead` moves the marker of every visible text channel to its newest message, the caller's own
  included. It returns the marker of each channel that has a message, whether or not it moved.
- Sending a message moves the author's marker to that message, since they have plainly read what they
  replied to (`NotificationCleanup`, on `message.created`).

**Every account has a floor**, a marker with `channel_id` all zeros. A channel without a marker of its own
counts as read up to the floor. A new member therefore does not see every old channel as unread, and
neither do the members of a server that has just gained read markers. `ReadFloorOnRegistration` sets the
floor when the account registers. An older account gets it the first time it asks for its state.

### What counts as unread

A channel is unread when its newest message *from somebody else* is after the marker.
`GetNotificationState` returns, for every text channel the caller can see:

- that message (`latest`, found with `ITextMessageStore.FindLatestAsync` excluding the caller)
- the marker (`read_up_to`)
- the channel's own mute

It also returns the server's mute.

Changes are published to the account's own streams only (`EventAudiences.Only`), so its devices follow
along and nobody else hears. `notifications.read_markers` carries read markers, and `notifications.mute`
the mute that changed. See [Events](events.md#notifications).

## Mutes

A mute applies to one channel or to the whole server (scope id all zeros, which also covers channels
created later). It may have an end time, and without one it lasts until it is turned off. A client offers
15 minutes, 1 hour, 8 hours, 24 hours or until turned back on, but the server takes any end in the future.
An end that has passed is `invalid_mute`, and so is a missing scope.

`SetMute` replaces the mute on that scope, or removes it when none is given. A channel the caller cannot
see is not found. The server stores mutes for channels of any type, although only text channels have
markers.

A channel is quiet while either it or the server is muted. For the server, muting only stops
[pushes](#phone-pushes). Showing a muted channel without an unread dot is up to the client.

Ended mutes stay in the table and are ignored when read, because removing them would mean a write on every
read.

## Phone pushes

A phone with the app closed has no event stream, so the server pushes to it. A self-hosted server cannot
hold the app's Apple and Google credentials. It sends pushes through the [push gateway](push-gateway.md)
its owner names (the owner's own, on their own domain) and tells clients which one in `GetServerInfo`
(`push_gateway_url`).

Without `notifications.pushGatewayUrl` ([Configuration](configuration.md#notifications)) the server sends
no pushes, and `RegisterPushTarget` is refused with `push_unavailable`. With notifications off it sends
none either, and every call is refused with `notifications_disabled` first.

### Registering

`RegisterPushTarget` takes:

| Field | What it is |
|---|---|
| Platform | APNs or FCM |
| Gateway token | What the phone got from the gateway, at most 2048 characters. It is opaque here: the server never sees the raw device token |
| Payload key | 32 bytes the phone made |
| Tag | The phone's own label for this server, at most 64 characters |

A malformed one is `invalid_push_target`. The call needs a session bound to a device (`device_required`
otherwise). Each device has one target, and registering again replaces it. `UnregisterPushTarget` removes
it.

### When a push is sent

[`PushDispatcher`](../RaindropServer/Notifications/PushDispatcher.cs) is both the handler for
`message.created` and a hosted service. The handler only queues the message, so posting never waits for a
gateway. A worker then pushes to each device for which all of these hold:

- The device has no event stream open (`IEventConnectionRegistry.HasDeviceConnection`). A device with a
  stream, hidden or not, shows the message itself.
- Its account can see the channel and did not write the message.
- That account has muted neither the channel nor the server.

The queue holds `MaximumPendingPushes` (1000) and drops new work when full, since a push minutes late is
worth less than a slow server. A restart loses it. Eight pushes are sent at once. A push the gateway could
not take is tried `PushAttempts` (3) times in all, one second and then two seconds apart. Neither option
has a `raindrop.json` setting; both are on `NotificationOptions`.

### What is sent

A push is the proto3 JSON of `PushPayload` ([RaindropProto](../../RaindropProto/docs/notifications.md)):
the channel's id and name, the message id, the author's id and name, the time to the millisecond, and the
tag. The name of a [direct channel](channels.md#direct-messages) is reserved and means nothing, so there
the payload has `direct: true` and the phone says it is a direct message.

It is encrypted with AES-256-GCM under the device's payload key and sent as
`nonce (12 bytes) ‖ ciphertext ‖ tag (16 bytes)`. The gateway, Apple and Google see only that, its size and
a **collapse id**. The collapse id is an HMAC-SHA-256 of the channel under the device's key. It makes a
channel's pushes replace each other on the phone, but names the channel to nobody and differs between
devices.

### Sending it to the gateway

`HttpPushGateway` posts to `{pushGatewayUrl}/v1/push` with `gateway_token`, `payload` (base64),
`collapse_id` and `kind` (`message` or `clear`). The timeout is `notifications.pushTimeoutSeconds`.

| Answer | What the server does |
|---|---|
| 2xx | Counts the push as delivered |
| 410 | The device's token is gone, so it **deletes the target** |
| Anything else (another status, a timeout, no network) | Treats it as a failure worth retrying |

The gateway's own list is in its [status table](push-gateway.md#status-codes).

### Clearing

Once a member has read the newest message from others, their phones may still show a notification for it.
The server queues a `clear` push (a `PushClear` payload for the channel) to the account's other devices
that have no event stream open, leaving out the device that did the reading. Clearing is best effort: a
push can be lost, and iOS may delay or skip silent pushes.

## Cleanup

`NotificationCleanup` removes state when what it belongs to goes:

| When | What goes |
|---|---|
| A channel is deleted | Its markers and mutes |
| A member leaves | All their markers, mutes and push targets |
| A device is revoked | That device's push target |
| An identity is reset | All the account's push targets |

## Notification API

All calls are authenticated. `raindrop.v1.NotificationService`:

| RPC | Purpose |
|---|---|
| `GetNotificationState` | Every visible text channel's `latest`, `read_up_to` and mute, and the server's mute |
| `MarkChannelRead` | Move a channel's marker up to a message; answers the marker as it now is |
| `MarkServerRead` | Move every visible channel's marker to its newest message |
| `SetMute` | Mute a channel or the server, with an optional end; no mute clears it |
| `RegisterPushTarget` | Register this device for pushes. Needs a device-bound session |
| `UnregisterPushTarget` | Stop pushing to this device |

The contracts are in
[`NotificationContracts.cs`](../RaindropServer/Notifications/NotificationContracts.cs).

Error codes: `notifications_disabled` (the owner has notifications off), `message_not_found`,
`invalid_mute`, `device_required`, `push_unavailable` and `invalid_push_target`, plus the
[channel error codes](channels.md#error-codes) for a channel that is not there or is not a text channel.

## What is registered

`AddRaindropNotifications` (called by `AddRaindropServer`, with its `configureNotifications`) registers
`NotificationService`, `PushDispatcher`, the default `IPushGateway` (`HttpPushGateway`),
`NotificationCleanup`, `ReadFloorOnRegistration` and `PushGatewayStartupCheck`. See
[gRPC services](grpc-services.md#addraindropnotificationsconfigure). A plugin or a test replaces
`IPushGateway` to send pushes elsewhere; register yours first.

The stores are part of the database module (see [Database modules](database-modules.md#schema)).

`GrpcEventConnection` and `EventHub` handle streams that are [hidden](events.md#hidden-streams) from
[presence](members.md), so that a client can follow every server it is signed in to without showing as
online in all of them.

Tests are in `RaindropServer.Tests/NotificationTests.cs`, and the store cases in `StoreTests`.

## Related

- [Messages](messages.md): message positions, history paging and reading around a message.
- [Events](events.md): `notifications.read_markers`, `notifications.mute` and hidden streams.
- [Push gateway](push-gateway.md): what the gateway does with a push.
- [Configuration](configuration.md#notifications): `pushGatewayUrl` and `pushTimeoutSeconds`.
