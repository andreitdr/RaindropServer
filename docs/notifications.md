# Notifications

Each account has, on each server, a read marker per channel, some mutes, and a push target per phone.
The server keeps them so that every device of the account agrees on what is unread and what is quiet,
and so that it can tell a phone about a message when no app is listening. The wire side is described in
RaindropProto's [notifications doc](../../RaindropProto/docs/notifications.md); the client side in
RaindropClient's [notifications doc](../../RaindropClient/docs/notifications.md).

The code is in [`RaindropServer/Notifications/`](../RaindropServer/Notifications/). The gRPC service is
[`NotificationGrpcService`](../RaindropServer.Grpc/Services/NotificationGrpcService.cs). A server
advertises the capability `notifications.v1` (`ServerIdentity.NotificationsCapability`), together with
`history.around.v1` (`ServerIdentity.HistoryAroundCapability`, see [Messages](messages.md#reading-around-a-message-and-forwards)).
`ServerCli` advertises `history.around.v1` always, and `notifications.v1` only while the owner has
turned notifications on.

## The owner's switch

Whether this server keeps its members' read state and mutes, and whether anything leaves it for a push
gateway, is the owner's choice. `notifications.enabled` ([Configuration](configuration.md#notifications),
`RAINDROP_NOTIFICATIONS_ENABLED`) is **off by default**, and [`deploy.sh`](deployment.md#the-server-setup-notifications)
asks the question. While it is off:

- the server does not advertise `notifications.v1`, so a client shows no unread dots and offers no mute,
  and never asks;
- `NotificationService` refuses every call with `notifications_disabled` (`UNAVAILABLE`);
- nothing is stored or published: `OnMessageSentAsync` returns before it records or queues anything;
- the handshake carries no `push_gateway_url`, and no push is sent (`NotificationOptions.ActiveGateway`
  is null whatever `pushGatewayUrl` says; setting one while off is a configuration warning).

At startup, [`PushGatewayStartupCheck`](../RaindropServer/Notifications/PushGatewayStartupCheck.cs) (and
`ServerCli check`) asks the gateway's `<url>v1/health` when notifications are on with a URL. See
[Configuration](configuration.md#going-and-looking) for what is a warning and what an error.

**The state lives on each server, per account.** Servers are independent, so one server cannot know
what an account has read on another. And the server needs the mutes itself, to skip pushes.

**Notifications never carry message text.** Messages are end-to-end encrypted, so the server cannot
read them. A notification says who wrote, and where.

## Read markers

A marker is a position in a channel: the `sent_at` and `message_id` of a message, compared in the
timeline's own order (time first, then the id as text). It is the same order history is paged in, so a
marker and a cursor never disagree. That is also why message times are cut to the microsecond (see
[Messages](messages.md#history-paging)).

- **Markers only move forward.** `IReadMarkerStore.AdvanceAsync` leaves a marker alone when the new
  position is not later. Marking an old message read after a newer one changes nothing, and the answer
  carries the marker as it now is.
- **Every account has a floor.** It is a marker with `channel_id` all zeros. A channel without a marker
  of its own counts as read up to the floor, so a new member does not see every old channel as unread,
  and neither does a server that has just gained read markers. `ReadFloorOnRegistration` sets it when
  the account registers. An older account gets it the first time it asks for its state.
- **Sending a message moves the author's marker** to that message, since they plainly have read what
  they replied to (`NotificationCleanup`, on `message.created`).
- **`MarkChannelRead`** moves the marker to a message in that channel. A channel the caller cannot see
  is not found, and so is a message that is not in the channel (`message_not_found`).
- **`MarkServerRead`** moves every visible text channel to its newest message, the caller's own
  included, and returns the markers that moved.

A channel is unread when its newest message *from somebody else* is after the marker.
`GetNotificationState` returns that message (`latest`, found with `ITextMessageStore.FindLatestAsync`
excluding the caller), the marker (`read_up_to`) and the channel's own mute for every text channel the
caller can see, plus the server's mute.

A change is published to the account's own streams only (`EventAudiences.Only`), so every device
follows it and nobody else hears: `notifications.read_markers` carries the markers that moved, and
`notifications.mute` the mute that changed. See [Events](events.md).

## Mutes

A mute applies to one channel, or to the whole server (scope id all zeros, which also covers channels
created later), and may have an end time. Without one it lasts until it is turned off. A client offers
15 minutes, 1 hour, 8 hours, 24 hours or until turned back on, but the server takes any end in the
future; an end that has passed is `invalid_mute`.

`SetMute` replaces the mute on that scope, or removes it when none is given. A channel the caller cannot
see is not found. Ended mutes stay in the table and are ignored when read: removing them would be a
write on every read. A channel is quiet while either it or the server is muted. The server stores
mutes of any channel type, but only text channels have markers. Muting changes nothing for the
server except that [pushes](#phone-pushes) stop. It is the client that shows a muted channel without
an unread dot.

## Phone pushes

A phone with the app closed has no event stream, so the server pushes to it. Self-hosted servers cannot
hold the app's Apple and Google credentials, so a server sends pushes through the
[push gateway](push-gateway.md) its owner names (the owner's own, on their own domain), and tells
clients which one in `GetServerInfo` (`push_gateway_url`). Without `notifications.pushGatewayUrl`
([Configuration](configuration.md#notifications)), or with notifications off, the server sends no
pushes, and `RegisterPushTarget` is refused with `push_unavailable` (with notifications off, every call
is refused with `notifications_disabled` first).

### Registering

`RegisterPushTarget` takes a platform (APNs or FCM), the **gateway token** the phone got from the
gateway (opaque here; the server never sees the raw device token), a 32-byte **payload key** the phone
made, and a **tag**, the phone's own label for this server, of at most 64 characters. It needs a session
bound to a device (`device_required` otherwise), and stores one target per device, replacing any earlier.
A malformed one is `invalid_push_target`. `UnregisterPushTarget` removes it.

### When a push is sent

[`PushDispatcher`](../RaindropServer/Notifications/PushDispatcher.cs) is the handler for
`message.created` and a hosted service in one. The handler only puts the message on a queue, so posting
a message never waits for a gateway. A worker sends each device a push when all of these hold:

- the device has no event stream open (`IEventConnectionRegistry.HasDeviceConnection`). One that has
  one, hidden or not, shows the message itself;
- its account can see the channel and did not write the message;
- neither the channel nor the server is muted by that account.

The queue holds `MaximumPendingPushes` (1000) and drops new work when full, since a push minutes late is
worth less than a slow server. It is lost on a restart. Eight pushes are sent at once. A push the gateway
could not take is tried `PushAttempts` (3) times in all, one second and then two seconds apart. These
two have no `raindrop.json` setting; they are on `NotificationOptions`.

### What is sent

A push is the proto3 JSON of `PushPayload` ([RaindropProto](../../RaindropProto/docs/notifications.md)):
the channel's id and name, the message id, the author's id and name, and the time (to the millisecond),
plus the tag. For a [direct message](channels.md#direct-messages) the name is reserved and means nothing, so the
payload has `direct: true` and the phone says it is a direct message. It is encrypted with AES-256-GCM under the device's payload key and sent as
`nonce (12 bytes) ‖ ciphertext ‖ tag (16 bytes)`. The gateway, Apple and Google see only that, the
size, and a **collapse id**: an HMAC-SHA-256 of the channel under the device's key, so a channel's
pushes replace each other on the phone, and it names the channel to nobody and differs between devices.

`HttpPushGateway` posts it to `{pushGatewayUrl}/v1/push` as `gateway_token`, `payload` (base64),
`collapse_id` and `kind` (`message` or `clear`), with `notifications.pushTimeoutSeconds` as the timeout.
A 2xx is delivered, **410 means the device's token is gone and the target is deleted**, and anything
else (another status, a timeout, no network) is a failure worth retrying. See
[the gateway's status table](push-gateway.md#status-codes).

### Clearing

When a read makes the newest message from others read, the account's phones are showing something stale.
The server queues a `clear` push (a `PushClear` payload for the channel) to the account's other devices
without an open stream, apart from the device that did the reading. Clearing is best effort: a push can
be lost, and iOS may delay or skip silent pushes.

## Cleanup

`NotificationCleanup` removes state when what it belongs to goes:

| When | What goes |
|---|---|
| a channel is deleted | its markers and mutes |
| a member leaves | all their markers, mutes and push targets |
| a device is revoked | that device's push target |
| an identity is reset | all the account's push targets |

## Notification API

All authenticated. `raindrop.v1.NotificationService`:

| RPC | Purpose |
|---|---|
| `GetNotificationState` | Every visible text channel's `latest`, `read_up_to` and mute, and the server's mute |
| `MarkChannelRead` | Move a channel's marker up to a message; answers the marker as it now is |
| `MarkServerRead` | Move every visible channel's marker to its newest message |
| `SetMute` | Mute a channel or the server, with an optional end; no mute clears it |
| `RegisterPushTarget` | Register this device for pushes; needs a device-bound session |
| `UnregisterPushTarget` | Stop pushing to this device |

The contracts are in
[`NotificationContracts.cs`](../RaindropServer/Notifications/NotificationContracts.cs). Error codes:
`notifications_disabled` (the owner has notifications off), `message_not_found`, `invalid_mute`,
`device_required`, `push_unavailable`, `invalid_push_target`, and
the [channel error codes](channels.md#error-codes) for a channel that is not there.

## What is registered

`AddRaindropNotifications` (called by `AddRaindropServer`, with its `configureNotifications`) registers
`NotificationService`, `PushDispatcher`, the default `IPushGateway` (`HttpPushGateway`),
`NotificationCleanup`, `ReadFloorOnRegistration` and `PushGatewayStartupCheck`. See [gRPC services](grpc-services.md#addraindropnotificationsconfigure).
The stores are part of the database module: [Database modules](database-modules.md#schema). A plugin
or a test replaces `IPushGateway` to send pushes elsewhere; register yours first.

`GrpcEventConnection` and `EventHub` carry the other half: streams that are hidden from presence (see
[Events](events.md#hidden-streams) and [Members](members.md)), so that a client can follow every server
it is signed in to without showing as online in all of them.

Tests are in `RaindropServer.Tests/NotificationTests.cs`, and the store cases in `StoreTests`.

## Related

- [Messages](messages.md): message positions, history paging and reading around a message.
- [Events](events.md): `notifications.read_markers`, `notifications.mute` and hidden streams.
- [Push gateway](push-gateway.md): what the gateway does with a push.
- [Configuration](configuration.md#notifications): `pushGatewayUrl` and `pushTimeoutSeconds`.
