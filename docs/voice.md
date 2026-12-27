# Voice channels

A voice channel is a group call. Members join and leave whenever they like, and everyone in the call
hears everyone else. This page covers the server's side of calls: who may do what, camera video, screen
sharing, encryption, the API, and running the LiveKit media server that carries the media.

## Contents

- [Overview](#overview)
  - [Who does what](#who-does-what)
  - [Where the code is](#where-the-code-is)
- [Permissions](#permissions)
  - [How the media server enforces them](#how-the-media-server-enforces-them)
  - [Muting an administrator](#muting-an-administrator)
  - [Permission rollouts](#permission-rollouts)
- [State](#state)
- [Camera video](#camera-video)
  - [Turning a camera on](#turning-a-camera-on)
  - [The cap on cameras](#the-cap-on-cameras)
- [Screen sharing](#screen-sharing)
  - [Starting a share](#starting-a-share)
  - [A window's sound](#a-windows-sound)
  - [The cap on shares](#the-cap-on-shares)
  - [How good a share may be](#how-good-a-share-may-be)
- [Keeping Raindrop and LiveKit in step](#keeping-raindrop-and-livekit-in-step)
  - [The maintenance loop](#the-maintenance-loop)
  - [When LiveKit is down, or already done](#when-livekit-is-down-or-already-done)
  - [A client that crashes](#a-client-that-crashes)
  - [Role, session and channel changes](#role-session-and-channel-changes)
- [The signalling relay](#the-signalling-relay)
- [End-to-end encrypted calls](#end-to-end-encrypted-calls)
  - [The key](#the-key)
  - [The server's part](#the-servers-part)
  - [What clients refuse](#what-clients-refuse)
- [Voice API](#voice-api)
  - [Calls](#calls)
  - [`VoiceParticipant`](#voiceparticipant)
  - [Error codes](#error-codes)
  - [Events](#events)
- [Configuration](#configuration)
  - [The LiveKit key and secret](#the-livekit-key-and-secret)
  - [What is checked at startup](#what-is-checked-at-startup)
- [Running LiveKit](#running-livekit)
  - [With Docker](#with-docker)
  - [Without Docker](#without-docker)
  - [On a real server](#on-a-real-server)
  - [Finding LiveKit's address](#finding-livekits-address)
  - [When a participant joins and is removed without a connection](#when-a-participant-joins-and-is-removed-without-a-connection)
- [Seams for plugins](#seams-for-plugins)
- [Related](#related)

## Overview

Members can mute themselves, or deafen themselves, which stops them hearing anyone and also mutes them.
A moderator can mute somebody for everyone. Per-member volume and "mute just for me" exist only in the
client and never reach the server.

### Who does what

Raindrop makes the decisions. A media server only carries the media.

| Raindrop decides | The media server does |
|---|---|
| who may see, join, speak, show their camera and share their screen in a channel (roles and permissions) | receives each participant's microphone, camera and screen share |
| who is in which call, and their mute, deafen, camera and share state | forwards them to everybody else in the room (it is an SFU) |
| moderator mutes, stored so they survive restarts | refuses any source its grant does not allow |

The media server Raindrop supports is LiveKit, running as a sidecar next to the server. It sits behind
the `IVoiceTransport` seam, so nothing in `VoiceService` knows which one it is talking to. The join
response names the transport (`transport: "livekit"`), and a client picks its engine by that name.

```
client ──gRPC: calls + event stream (pinned TLS)───▶ Raindrop ──Twirp protobuf (private HTTP)──▶ LiveKit
   │                                                    ▲  VoiceService: permissions, roster, mutes
   └──LiveKit signalling ──▶ /api/channels/voice/signal/rtc  (relayed by Raindrop, same pinned TLS)
   └──audio (DTLS-SRTP over UDP 7882, TCP 7881 fallback) ─────────────────────────────────▶ LiveKit
```

### Where the code is

| Piece | Where |
|---|---|
| Rules and state, whatever the transport | `RaindropServer/Channels/Voice/` |
| The LiveKit transport | `RaindropServer.Voice.LiveKit/` |
| Call control on the wire | `raindrop.v1.VoiceService` ([`voice.proto`](../../RaindropProto/raindrop/v1/voice.proto)), served by [`VoiceGrpcService`](../RaindropServer.Grpc/Services/CommunityServices.cs) |
| The route of the signalling relay | [`VoiceSignalRoutes`](../RaindropServer/Channels/Voice/VoiceSignalRoutes.cs) |

## Permissions

Voice uses the same server-wide roles as everything else (see
[Roles & permissions](roles-and-permissions.md)):

| Permission | Wire name | Allows | Without it |
|---|---|---|---|
| `ViewChannel` | `view_channel` | Seeing the voice channel | Neither the channel nor its call exists for you |
| `Connect` | `connect` | Joining the call | You cannot join |
| `Speak` | `speak` | Being heard | You join as a listener: you are `suppressed`, and LiveKit refuses your microphone |
| `Video` | `video` | Being seen | You are `camera_suppressed`, and LiveKit refuses your camera |
| `ScreenShare` | `screen_share` | Sharing a screen or a window | You are `screen_share_suppressed`, and LiveKit refuses your share |
| `MuteMembers` | `mute_members` | Muting or unmuting somebody for everyone | You can only mute yourself |

- `video` is separate from `speak`, so a member can be heard without being seen.
- `screen_share` is separate from `video`, so an owner can let members be seen without letting them put a
  film in front of the whole call. A window's sound also needs the sharer to be able to speak.
- `mute_members` is checked server-wide, never per channel, because a mute follows its target into every
  call.

`connect`, `speak`, `video` and `screen_share` are in the `everyone` role by default. A server that is
older than one of them receives it once, through a [permission rollout](#permission-rollouts).

### How the media server enforces them

The permissions hold at the media server as well as in the UI.

Everything a participant may send is one `VoicePublishGrant`: microphone, camera, screen, and the
screen's sound. It is derived from their record (`VoiceParticipantRecord.Publish`) and handed to the
transport whole, because LiveKit replaces a participant's permission object and does not merge into it.

A LiveKit token turns that grant into two claims. `canPublish` is true if any of the four is granted, and
`canPublishSources` names exactly the granted ones (`microphone`, `camera`, `screen_share`,
`screen_share_audio`). The list is never empty, because LiveKit reads an empty list as "every source". A
participant who may send nothing gets `canPublish: false`, and that is what refuses them.
`screen_share_audio` is never named without `screen_share`. `LiveKitJwt.PublishableSources` holds these
rules, and both the join token and `UpdateParticipant` use it.

A change during a call is pushed with LiveKit's `UpdateParticipant`, and LiveKit withdraws any track
whose source the new grant no longer names:

- Losing `view_channel` or `connect` removes the participant, with reason `permission_lost`.
- Losing `video` turns their camera off, and losing `screen_share` ends their share. The rest of their
  call goes on.

### Muting an administrator

Only an administrator may mute an administrator for everyone, in the same spirit as "you cannot hand out
what you do not hold". This can never lock anybody out, because an administrator can always unmute
themselves.

### Permission rollouts

`RoleOptions.DefaultMemberPermissions` only seeds a new server. On an existing server upgraded to a build
with voice, nobody but its administrators could join a call. `PermissionRollouts.All`
(`Roles/PermissionRollouts.cs`) fixes that by listing the permissions a build introduces for everybody.
The voice ones are:

- `new("voice", Connect | Speak)`
- `new("voice-video", Video)`, from the build that added camera video
- `new("voice-screen-share", ScreenShare)`, from the build that added screen sharing

How rollouts work:

- On startup, `EnsureBuiltInRolesAsync` ORs each rollout not yet recorded into the `everyone` role, then
  records it in `raindrop_permission_rollouts`.
- Each rollout is offered exactly once, so an owner who removes those permissions afterwards keeps them
  removed.
- A fresh server records every rollout without granting anything, since its seed already reflects this
  build.
- The list lives in code and not in configuration. The shipped `raindrop.json` names default permissions
  explicitly, and an owner's older copy of it must not decide whether members ever receive a new one.

See [Roles & permissions](roles-and-permissions.md#permission-rollouts) for the general mechanism.

## State

Who is in which call lives in memory, like sessions (`IVoiceStateStore`, by default
`InMemoryVoiceStateStore`). A call cannot outlive the process that admitted its participants, because
their sessions do not outlive it either.

Each operation on the store is a whole decision:

| Operation | Possible answers besides success |
|---|---|
| `JoinAsync(record, capacity)` | full; moved from another call; replaced an earlier join of the same call |
| `SetCameraAsync(on, cameraCapacity)` | full; not allowed |
| `SetScreenShareAsync(on, kind, audio, shareCapacity)` | full; not allowed; muted |

That makes capacity, both caps and "one call per member per server" atomic. Two members racing for the
last place in the call, the last camera place or the last sharing place cannot both win.

Each record keeps the session token that joined, so logging out on one device ends that device's call and
no other.

Mutes for everyone are different. They are stored in `raindrop_voice_mutes` (`IVoiceMuteStore`, one row
per muted member), survive restarts and rejoins, and can be lifted while the member is not in a call.

## Camera video

The capability is `voice.video.v1`. The server advertises it when a media server is configured and
`voice.maximumCameraPublishers` is above zero. It is a new capability name and not a protocol version
bump, which is how every additive feature is announced: a client too old to know it shows no camera
button.

### Turning a camera on

The camera grant follows the camera being on, not the permission. That is what makes the cap real:

1. A member joins. Their token names `microphone` only, whatever their permissions say. Joining never
   starts a camera, so `VoicePublishGrant.Camera` is false at that point.
2. They call `SetVoiceSelfState(camera_on: true)`. The server checks `video`, counts the cameras already
   on in that call, and either refuses (`missing_permission` or `camera_limit_reached`) or records it.
3. Once it is recorded, the server pushes the new grant to LiveKit through `UpdateParticipant`, which
   adds `camera` to `canPublishSources`. The client waits for LiveKit's permission update and then
   publishes.
4. Turning the camera off reverses this. A client stops publishing before it tells the server, so the
   grant is never withdrawn from under a live publication.

A client that ignores a refusal still cannot send, because LiveKit was never told to accept its camera.
`VoiceParticipantRecord.CanPublishCamera` is `CameraOn && !CameraSuppressed`. Unlike `CanSpeak`, it
requires the member to have asked.

Losing `video` during a call turns the camera off as well as forbidding it (`ReevaluateAsync`). The record
then never claims a camera nobody is allowed to see, and the grant no longer names the camera.

### The cap on cameras

`voice.maximumCameraPublishers` (6 by default) applies per call, not per server. It is counted inside
`IVoiceStateStore.SetCameraAsync`, so two members racing for the last place cannot both win.

The default is far below `maximumParticipants` on purpose. Every camera is sent to everybody else, so six
cameras in a call of 25 is already about 150 video streams out of the media server. Zero switches camera
video off entirely, and the capability with it.

## Screen sharing

The capability is `voice.screen.v1`. The server advertises it when a media server is configured and
`voice.maximumScreenShares` is above zero. It is separate from `voice.video.v1` because an owner can
switch either off without the other.

A share is a whole screen or one window (`ScreenShareKind`). That is a closed set, so it is an enum on the
wire, and the domain uses the names `screen` and `window`. A window may also carry its own sound. A screen
never does, because the host's sound is never sent.

The server cannot see what a client captures, since the media is end-to-end encrypted. It enforces that
rule through the grant: `screen_share_audio` is only ever added for a window.

### Starting a share

Sharing works like the camera, for the same reason:

1. Joining grants no share.
   `SetVoiceSelfState(screen_share_on: true, screen_share_kind, screen_share_audio)` checks
   `screen_share`, counts the shares already running in that call inside
   `IVoiceStateStore.SetScreenShareAsync`, and either refuses (`missing_permission` or
   `screen_share_limit_reached`) or records it.
2. Once it is recorded, the server pushes the grant to LiveKit, which adds `screen_share` to
   `canPublishSources`, and `screen_share_audio` for a window with sound. The client waits for that grant
   and then publishes.
3. Stopping reverses it, and the client unpublishes first.

`VoiceParticipantRecord.CanPublishScreen` is `ScreenShareOn && !ScreenShareSuppressed`.

`SetVoiceSelfState` always carries the whole state: mute, deafen, camera and share, with every field read.

- A client that leaves the share out of a mute toggle ends the share.
- A share that is already running arrives again with every toggle, and is only touched when something
  about it differs.
- A running share that changes what it carries keeps the place it has and is never told the call is full.
  This happens, for example, when sound is switched off because it could not be captured.
- A share with no kind, or a screen with sound, is `invalid_payload`, and none of that request is applied.

### A window's sound

`CanPublishScreenAudio` is true when the screen may be published, the share is a window, sound was asked
for, and the member `CanSpeak`.

A window's sound follows the right to speak and not the share. A member who is muted for everyone, or who
lacks `speak`, sends no sound into the call whatever its source:

- Asking for the sound then is refused with `missing_permission`. The store decides this, so a mute
  landing at the same moment cannot be overtaken.
- A mute for everyone, or losing `speak`, during a share clears `screen_share_audio` and withdraws only
  that source. The picture stays.
- Lifting the mute does not bring the sound back. LiveKit has withdrawn the track, and only the sharer can
  start it again.

Muting yourself does not stop it. The window's sound is its own track, separate from the microphone.

### The cap on shares

`voice.maximumScreenShares` (2 by default) is per call. Zero switches screen sharing off, and the
capability with it. Losing `screen_share` during a call ends a running share (`ReevaluateAsync`).

### How good a share may be

Two settings are the best a shared screen may be sent at on this server:

| Setting | Values | Default |
|---|---|---|
| `voice.maximumScreenShareHeight` | 480, 720 or 1080 | 1080 |
| `voice.maximumScreenShareFrameRate` | 15, 24, 30 or 60 | 60 |

They are closed sets and not ranges. A client sends a share in fixed sizes and rates, and nothing could
aim at a ceiling between two of them, so any other value is a startup error that names the accepted ones.
A sharer picks their own maximum up to this ceiling, or leaves it automatic, which aims for 1080p at 30.

Clients honour the ceiling. The server cannot enforce it. A call's media is end-to-end encrypted and
travels through the media server, never through Raindrop, so this server has no frame to measure and
nothing it could refuse. It advertises the ceiling in `GetVoiceStatus.maximum_screen_share_height` and
`.maximum_screen_share_frame_rate`, both 0 when it carries no screen sharing. A Raindrop client holds its
own share to them and greys out what they rule out. What an owner gains by lowering them is bandwidth on
the media server.

The largest version of a share may use at most this much, in kbit/s (`VoiceOptions.ScreenShareBitrate`,
kept equal to the client's `shareTopBitrate`):

| | 15 | 24 | 30 | 60 |
|---|---|---|---|---|
| 480p | 500 | 700 | 800 | 1200 |
| 720p | 1200 | 1600 | 2000 | 3000 |
| 1080p | 2500 | 3200 | 4000 | 6000 |

- A watcher receives at most that. Clients only receive a share once their user chooses to watch it, and a
  watcher on a slower connection is sent one of two smaller versions the sharer also sends.
- The sharer sends that plus about half as much again for the smaller versions.
- These are maximums. A screen that is not changing costs a small fraction of them.
- The startup warning for more than three shares at once quotes the figure for the ceiling this server
  allows.

Choosing what to share, how a share is sized and sent, the versions it is sent in, and which platforms can
capture a window's sound all belong to the client. See its
[voice page](../../RaindropClient/docs/voice.md#screen-sharing).

## Keeping Raindrop and LiveKit in step

Raindrop does not use LiveKit's webhooks. They would have to call into Raindrop's self-signed HTTPS, which
LiveKit does not trust without extra setup. Join and leave are gRPC calls instead, so the roster changes
the instant somebody clicks. A member who has joined is pending (`connected: false`) until LiveKit reports
them.

### The maintenance loop

`VoiceMaintenanceService` is a single background loop with four jobs. Queued work and reconciliation share
it, so they never race each other.

- **At startup** it deletes every Raindrop room left on LiveKit. The restart logged everybody out, so no
  call can be adopted.
- **As work is queued** it pushes permission changes and disconnects people who left.
- **Every `ReconcileInterval` (5 s)** it compares Raindrop's record with LiveKit's, in both directions.
- **On shutdown** it ends every call, best-effort, within 3 s.

A reconcile pass does the following:

- A pending participant becomes connected once LiveKit reports them.
- A participant LiveKit has not reported for `JoinGrace` (20 s) is dropped (`disconnected`).
- A participant whose session is no longer active is dropped (`session_ended`).
- Anybody in a Raindrop room whom Raindrop did not admit is removed.
- A participant whose publishing permission on LiveKit differs from their grant is corrected.
- A room whose channel no longer exists is closed.

Removing people Raindrop did not admit matters because self-hosted LiveKit does not revoke a token when
its holder is removed. This sweep and the short token lifetime (2 min) are what keep a removed member from
walking back in. LiveKit refreshes the token of a connected participant, so long calls are unaffected.

### When LiveKit is down, or already done

A LiveKit outage is logged once, then retried quietly until it recovers.

"Already gone" counts as success. LiveKit answers a call about a room from the node holding it. Removing or
muting somebody at the moment they were leaving anyway comes back as `not_found` (404), or as
`unavailable` (503, `no response from servers`) after LiveKit has waited about 3 s for a node that had
closed. In both cases the state asked for has arrived, so neither is reported.

A call that names no room, such as listing the rooms, is treated as a failure. If nothing answers there,
LiveKit itself is in trouble, and a reconciler told "no rooms" would tear down every live call.

### A client that crashes

A crashed or killed client cannot call `LeaveVoice`, but the operating system closes its sockets, and the
signalling relay sees its LiveKit connection end. The relay reports every connection opening and closing to
`IVoiceSignalMonitor`, which `VoiceService` implements. When a member's last signalling connection in a
call has stayed closed for `SignalLossGrace` (5 s), they are dropped (`disconnected`): `voice.left` goes to
everybody, and LiveKit is told to remove them.

- LiveKit's SDK opens a new signalling connection within a second or two when it resumes after a network
  blip, and that cancels the removal.
- Only the join whose connection closed is removed. An app relaunched after a crash can come back on the
  same session token, so the join time (`JoinedAtUtc`) tells the old join from the new one.
- After a clean leave, `LeaveVoice` has already removed the member and the check finds nothing.
- If a transport has no relay, or the relay misses a connection, the `JoinGrace` sweep still drops the
  member.

### Role, session and channel changes

- `role.updated`, `role.deleted`, `member.roles` and `member.left` queue a re-check of every participant
  (`VoicePermissionWatcher`). Re-checks are coalesced, so a burst of changes costs one pass.
- A session change, such as a logout or leaving the server, queues a re-check of that member
  (`VoiceSessionListener`).
- Deleting a voice channel ends its call (`VoiceChannelModule`, reason `channel_deleted`). This is
  best-effort against LiveKit, unlike the message archive, which stops a deletion when it fails. A
  media-server outage must never stop a channel from being deleted.

## The signalling relay

Clients never talk to LiveKit's HTTP port. The join response gives `path: /api/channels/voice/signal`, and
the client connects to `wss://<the server it already pins>/api/channels/voice/signal`. LiveKit's SDK then
opens `…/rtc` and, after a failure, `…/rtc/validate`. `LiveKitSignalRelay` forwards those two paths and
their `rtc/v1` and `rtc/v1/validate` forms to LiveKit, and nothing else.

The relay does four things:

- **It keeps one certificate.** The signalling connection uses the same pinned, often self-signed, TLS
  certificate as everything else, so owners need no second one. Only LiveKit's media ports face the
  internet.
- **It checks who is connecting.** A connection is forwarded only for a token that Raindrop signed (or
  LiveKit refreshed) and that names a member Raindrop has admitted to that room, on a session that is
  still active. Anything else gets `401` with a plain-text reason, which LiveKit's client shows.
- **It notices clients that disappear.** It tells `IVoiceSignalMonitor` when each connection opens and
  closes. See [A client that crashes](#a-client-that-crashes).
- **It corrects LiveKit's address.** See [Finding LiveKit's address](#finding-livekits-address). Every
  other message is forwarded as it came.

This is the one route clients use that is not gRPC. It carries LiveKit's own protocol, a WebSocket with
LiveKit's protobuf inside, because that is what LiveKit's client SDK speaks. `VoiceSignalRoutes` maps
`/api/channels/voice/signal/{**path}` only when a transport registers an `IVoiceSignalRelay`. None of
Raindrop's own authentication runs there: the caller authenticates with LiveKit's token, not a Raindrop
session. The route answers GET and CONNECT, so a WebSocket works over HTTP/1.1, which dart:io uses, or
HTTP/2.

## End-to-end encrypted calls

Media is encrypted twice. DTLS-SRTP protects it as far as LiveKit. Inside that, each client's LiveKit frame
cryptor encrypts every frame (AES-GCM) before it leaves the device, for voice, camera and screen share
alike. LiveKit forwards frames it cannot decrypt, so neither the media server nor whoever runs it can hear
or see a call.

### The key

The key comes from the voice channel's MLS group, which uses the same
[delivery service](e2ee.md#the-delivery-service) as text channels. Its members are the devices of everyone
with `view_channel` and `connect`. A client exports the key as
`MLS-Exporter("raindrop/voice/v1", group id, 32)` for the group's current epoch and puts it in key slot
`epoch mod 16`, so the previous keys still decrypt frames in flight. Keys are never ratcheted, and a
decryption failure never turns encryption off.

One key covers every track in a call. There is no second label for video, and one would not help. LiveKit's
shared-key provider holds one key per ring slot for the whole room, and moving a participant to a new slot
moves all of their tracks together. Camera video and screen sharing therefore needed no change to the
crypto.

The key changes whenever the group's epoch does:

- somebody gains or loses access to the channel
- a device is revoked, and members reconcile it out
- every 10 minutes during a call, when the participant with the lowest member id rotates it

A participant who leaves a call keeps the key only as long as they stay in the channel's group, and while
they are in it they could still join the call anyway. Removing their access removes them from the group and
moves the key on.

### The server's part

The server holds no key. It does two things:

- It advertises `e2ee.voice.v1`, which tells clients that every call here is encrypted. A client that
  cannot get the key refuses to join, and never joins in the clear.
- Its LiveKit tokens grant no data channel (`canPublishData = false`), so nothing that could carry key
  material passes through LiveKit.

It can still see a call's metadata: who is in which call and when, speaking indicators, mute state, and
whether a camera or a screen share is on.

### What clients refuse

Media published without encryption, or not decrypting with the group's key, is never played or drawn. Audio
is kept silent, and a camera is neither rendered nor subscribed to. The call bar shows the state as a lock.
Clients also refuse to send a camera the frame cryptor did not take, and pin the video codec for that
reason. See the client's
[voice page](../../RaindropClient/docs/voice.md#codecs-and-the-frame-cryptor).

## Voice API

Every call needs a session. The service is `raindrop.v1.VoiceService`.

### Calls

| RPC | Request | Response |
|---|---|---|
| `GetVoiceStatus` | none | `{available, transport, maximum_participants, maximum_camera_publishers, maximum_screen_shares, maximum_screen_share_height, maximum_screen_share_frame_rate, participants}` |
| `JoinVoice` | `{channel_id, self_mute, self_deaf}` | `{channel_id, transport, url?, path?, token, expires_at, you, participants}` |
| `LeaveVoice` | `{channel_id}` | `{left}` |
| `SetVoiceSelfState` | `{self_mute, self_deaf, camera_on, screen_share_on, screen_share_kind, screen_share_audio}` | `{participant}` |
| `MuteVoiceMember` | `{user_id, muted}` | `{user_id, muted, changed}` |

**`GetVoiceStatus`** says whether voice works here, how many cameras and shares a call carries, the best a
share may be sent at (clients hold themselves to it), and everybody in every call the caller can see.
`transport` is `none` when there is no media server.

**`JoinVoice`** needs `connect`. Joining another call leaves the first. Joining the same call from another
device takes it over. `url` is absent in this version, because everything goes through the relay. It is in
the contract so that a transport can later point clients at a media server with its own TLS.

**`LeaveVoice`** is idempotent. Only the session that joined can leave, so a late leave from one device
cannot end another device's call.

**`SetVoiceSelfState`** is the whole state, and a field left out is read as off. Deafening always mutes too.
Mute and deafen only change icons and are always accepted. The camera and a share are decisions and can be
refused (`missing_permission`, `camera_limit_reached`, `screen_share_limit_reached`). A refused one leaves a
mute in the same request standing. A malformed share (`invalid_payload`) is refused whole.

**`MuteVoiceMember`** mutes or unmutes for everyone, and needs server-wide `mute_members`.

The relay at `/api/channels/voice/signal/{path}` is not part of this service and takes no Raindrop session
(see [The signalling relay](#the-signalling-relay)).

### `VoiceParticipant`

`{channel_id, user_id, self_mute, self_deaf, server_mute, suppressed, connected, joined_at, camera_on,
camera_suppressed, screen_share_on, screen_share_kind, screen_share_audio, screen_share_suppressed}`

This is the whole state of one member in one call. Clients merge it on `(channel_id, user_id)`.

### Error codes

These come on top of the [channel ones](channels.md#error-codes). Each arrives as described in
[gRPC services](grpc-services.md#errors).

| Code | Status | When |
|---|---|---|
| `voice_unavailable` | `UNAVAILABLE` | No media server is configured (`voice.provider` is null) |
| `channel_full` | `FAILED_PRECONDITION` | The call already holds `maximumParticipants` other members |
| `camera_limit_reached` | `FAILED_PRECONDITION` | The call already has `maximumCameraPublishers` other cameras on |
| `screen_share_limit_reached` | `FAILED_PRECONDITION` | The call already has `maximumScreenShares` other shares running |
| `invalid_payload` | `INVALID_ARGUMENT` | A share with no kind, or a screen share asking for sound |
| `not_in_voice` | `FAILED_PRECONDITION` | `SetVoiceSelfState` from a session that is not in a call |
| `member_not_found` | `NOT_FOUND` | `MuteVoiceMember` for somebody who is not an active member |
| `missing_permission` | `PERMISSION_DENIED` | See below |
| `wrong_channel_type` | `INVALID_ARGUMENT` | Joining a text channel |

`missing_permission` covers joining without `connect`, turning a camera on without `video`, starting a
share without `screen_share`, asking for a window's sound while unable to speak, muting somebody without
`mute_members`, and muting an administrator without being one.

### Events

| Event | Payload |
|---|---|
| `voice.state` | a `VoiceParticipant` |
| `voice.left` | `{channel_id, user_id, reason}` |

Both go to everyone who can see the channel and to the member themselves, so somebody removed because they
lost sight of the channel still hears about it. A takeover from another device sends `voice.state` only,
because the member is still in the call.

Reasons are open strings: `left`, `moved`, `disconnected`, `replaced`, `permission_lost`, `session_ended`,
`channel_deleted`, `server_ended`. Treat unknown ones as `left`. This build defines `replaced` but does not
send it. See [Events](events.md).

## Configuration

```jsonc
"voice": {
  "provider": null,              // "livekit" to switch voice on
  "maximumParticipants": 25,
  "maximumCameraPublishers": 6,  // cameras on at once in one call; 0 switches camera video off
  "maximumScreenShares": 2,      // shares at once in one call; 0 switches screen sharing off
  "maximumScreenShareHeight": 1080,    // 480 | 720 | 1080: the best a share may be sent at
  "maximumScreenShareFrameRate": 60,   // 15 | 24 | 30 | 60
  "startupCheck": "warn",        // off | warn | require: how hard to look for LiveKit at startup
  "livekit": {
    "apiUrl": "http://localhost:7880",
    "apiKey": null,              // whatever LiveKit itself was configured with
    "apiSecret": null,           // 32+ random characters; prefer the environment variable
    "allowWeakSecret": false
  }
}
```

Environment overrides: `RAINDROP_VOICE_PROVIDER`, `RAINDROP_VOICE_STARTUP_CHECK`,
`RAINDROP_LIVEKIT_API_URL`, `RAINDROP_LIVEKIT_API_KEY`, `RAINDROP_LIVEKIT_API_SECRET`,
`RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET`.

With `provider: null`, which is the default when the setting is left out, voice channels can still be
created and deleted. Joining is refused with `voice_unavailable`, and `GetVoiceStatus` reports
`available: false`. `livekit` with a missing key or secret is a startup error.

`apiUrl` is where this server reaches LiveKit, and it stays private. Plain `http://` is accepted only for a
loopback address or a single-label container name such as `http://livekit:7880`. Anything further away must
be `https://`. See [Transport security](transport-security.md#livekit).

`JoinGrace`, `SignalLossGrace` and `ReconcileInterval` (`VoiceOptions`), and the token lifetime, room
prefix (`raindrop-`) and request timeout (5 s) (`LiveKitOptions`), can be set in code only.

The console's `voice` command lists who is in which call.

### The LiveKit key and secret

The secret signs every join token, so anybody who knows it can join any call. Generate one:

```bash
openssl rand -base64 48
```

Put it in `RAINDROP_LIVEKIT_API_SECRET` and not in the file, because a secret in a file is also a secret in
every backup of it. LiveKit's own `--dev` values are refused outright (see the table below).

Nothing ships with a secret. The `ServerCli/raindrop.json` in this repository leaves `provider`, `apiKey` and
`apiSecret` null, so voice is off until you configure it. `docker-compose.yml` switches it on with the pair in
`.env`, and [`deploy.sh`](deployment.md#the-generated-env) generates that pair for you.

Releases up to 26.12.0 Beta 2 did ship a secret in `raindrop.json`, and it is public. Replace it wherever it is
still used, in a `.env` or in your own `raindrop.json`; `deploy.sh` replaces it in a server's `.env` by itself. A
server that took its voice settings from the shipped file has voice off after an upgrade, until you set
`voice.provider`, `apiKey` and `apiSecret`, or the variables above.

`allowWeakSecret` (or `RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET=true`) accepts a short, well-known or repetitive
secret with a warning. It exists for a throwaway LiveKit on your own machine. A server that anybody else
connects to has no reason to set it.

### What is checked at startup

A voice setting can be wrong in ways that leave a server running but unable to carry a call: a secret that
does not match LiveKit's, a port nothing listens on, the WebSocket address copied in place of the API one.
So voice is checked twice before the server listens, and the whole section is validated even when several
things are wrong at once (see [Configuration](configuration.md#startup-validation)).

#### Reading the settings

`LiveKitOptions.Validate` checks what belongs to LiveKit, and `VoiceOptions.Validate` the rules that hold
whichever media server carries the calls. These are refused:

| Refused | Why |
|---|---|
| a `provider` naming a media server this build does not have | the error lists what it does have, and what was probably meant |
| a `ws://` or `wss://` `apiUrl` | that is LiveKit's client address; this setting wants its HTTP API |
| an `apiUrl` with a path, query or credentials in it | Raindrop appends LiveKit's own API paths to it |
| plain `http://` to anything but loopback or a container name | join tokens would cross the network readable |
| a missing or quoted `apiKey` or `apiSecret`, or one with a control character | this is how an `.env` value arrives mangled |
| an `apiSecret` that is under 32 characters, well known, a placeholder (`${…}`, `<your secret>`, `change…`), or made of fewer than 8 distinct characters | anybody who guesses it can mint a token into any call |
| an `apiSecret` equal to the `apiKey` | the key names the server, and the secret proves it |
| a token lifetime over an hour | LiveKit cannot revoke a token, so a removed member could reconnect for that long |
| `maximumParticipants` outside 2 to 1000 | |
| `maximumCameraPublishers` outside 0 to 50, or `maximumScreenShares` outside 0 to 10 | |
| a `maximumScreenShareHeight` or `maximumScreenShareFrameRate` that is not one of the accepted values | see [How good a share may be](#how-good-a-share-may-be) |

These are only warnings, because the server runs, though perhaps not as its owner meant:

- an `apiUrl` with no port, or a `livekit` section filled in while `provider` is null
- whitespace around `apiUrl`, `apiKey` or `apiSecret`
- `maximumParticipants` above 50, where a full call's bandwidth starts to hurt
- more than 12 cameras or more than 3 shares at once, or more of either than the call holds members

#### Asking LiveKit

`LiveKitStartupCheck`, an `IStartupCheck` the module registers, looks for the LiveKit the settings describe.
It checks that the host resolves, that something answers, that it is LiveKit's API, and that it accepts this
key and secret. It also warns when LiveKit's clock is more than 30 seconds from this server's. Tokens carry
the time they were minted, so two machines that disagree make tokens that expire before they are used.

`startupCheck` decides how much an unreachable LiveKit matters, because a media sidecar and the server that
uses it are usually started together:

| `startupCheck` | A LiveKit that cannot be reached | A LiveKit that refuses these credentials, or is not LiveKit |
|---|---|---|
| `off` | not checked | not checked |
| `warn` (default) | warning; the server starts, and calls fail until LiveKit is up | error; the server does not start |
| `require` | error; the server does not start | error; the server does not start |

Waiting cannot fix a secret that does not match, so whenever the check runs, that is an error.

## Running LiveKit

### With Docker

`docker compose up -d livekit` runs `livekit/livekit-server` with the settings in
[`livekit.yaml`](../livekit.yaml) and the key pair from `.env`. It does not use `--dev`. Set it up once:

```bash
cp .env.example .env
openssl rand -base64 48
```

Put the generated value in `.env`, and give Raindrop the same pair:

```dotenv
LIVEKIT_API_KEY=raindrop
LIVEKIT_API_SECRET=<the generated secret>
LIVEKIT_NODE_IP=127.0.0.1       # leave it: Raindrop points each client at the address it used
```

```bash
RAINDROP_VOICE_PROVIDER=livekit \
RAINDROP_LIVEKIT_API_KEY=raindrop \
RAINDROP_LIVEKIT_API_SECRET=<the same secret> \
dotnet run --project ServerCli
```

The `server` service in `docker-compose.yml` depends on `livekit` and gets the pair from `.env` itself, and
[`deploy.sh`](deployment.md) sets both up on a host, with a pair it generates there. See
[Local development & Docker](local-development-and-docker.md#livekit-for-voice-channels).

The image is pinned (`v1.13.7` today) and is not `latest`. Raindrop drives LiveKit's room API (listing rooms
and participants, updating permissions, removing participants, deleting rooms) as Twirp in its binary
protobuf form, using a trimmed copy of LiveKit's own RoomService messages,
[`RaindropServer.Voice.LiveKit/Protos/livekit_room_service.proto`](../RaindropServer.Voice.LiveKit/Protos/livekit_room_service.proto).
The copy comes from the `livekit/protocol` commit that release is built against. LiveKit never renumbers a
field, so a newer image keeps working, but move the pin and that file together. The only JSON that crosses
that link is a Twirp error, which the Twirp spec always writes as JSON. `LiveKitRoomClient` reads its `code`
and `msg`.

### Without Docker

`brew install livekit`, then run it with the same key pair:

```bash
LIVEKIT_KEYS="raindrop: <the same secret>" livekit-server --bind 0.0.0.0 --node-ip 127.0.0.1
```

`livekit-server --dev` is quicker to type, but its key pair is `devkey` / `secret`, which Raindrop refuses
unless you also set `allowWeakSecret`.

### On a real server

- Give LiveKit its own key and secret, one pair per deployment, never shared or reused.
- Keep port 7880 private.
- Run LiveKit on the same host as Raindrop and leave `--node-ip` at `127.0.0.1`. Set `--node-ip`, or
  `rtc.use_external_ip: true`, only for a LiveKit on a host of its own.
- Open UDP 7882 (media) and TCP 7881 (fallback) to the internet.

### Finding LiveKit's address

LiveKit runs in a container and cannot see the address its host is reached by, so it advertises its
`--node-ip`, `127.0.0.1` by default. Nobody has to correct that. `LiveKitSignalRelay` already carries every
signalling message, and it knows the address each client reached Raindrop by: the host the client asked for,
with a name resolved on the server. On the way to the client, `LiveKitCandidateRewriter` replaces the
address in every loopback ICE candidate with that one, in the SFU's `offer` and `answer` SDPs and in each
`trickle`. A loopback node IP says "on the same host as Raindrop", and LiveKit's media ports are published
on that host, so a client that reached Raindrop can reach them there too.

- A client on the server's own machine (`localhost`) is left alone, because loopback is right for it.
- A candidate on any other address was configured on purpose (`--node-ip` set to a public address, or a
  LiveKit on its own host). It is forwarded untouched, as is every message carrying no candidate.
- The rewriter works from a trimmed copy of `livekit_rtc.proto` (`RaindropServer.Voice.LiveKit/Protos/`) and
  changes only those three kinds of message. The fields the copy leaves out are kept as unknown fields and
  written back as they came. A message over 1 MiB is too large to be an SDP and is streamed on unread.

### When a participant joins and is removed without a connection

LiveKit may log `starting RTC session` and then `removing participant without connection` for the same
member, over and over. The signalling reached it and the media never did. The relay is rarely the cause: it
either forwards the whole stream or fails the WebSocket outright, and the `participantInit` LiveKit logs
proves the join arrived intact. The candidate lists in the `removing participant without connection` line
say which side ran out of ways to connect:

- **No `[remote]` candidates at all.** The client never got as far as gathering. Look in its own logs.
- **`[remote]` candidates, but every one of them `tcp … :9`.** Those are ICE-TCP active placeholders. A
  client offering nothing else has no UDP transport. On a sandboxed macOS build that means the app is
  missing `com.apple.security.network.server`; see the client's
  [voice page](../../RaindropClient/docs/voice.md#platform-setup).
- **`[local]` candidates naming an address the client cannot reach**, such as `127.0.0.1` when the client is
  on another machine, or a container address. With `--node-ip` at `127.0.0.1` the relay rewrites loopback to
  the address the client used. A `127.0.0.1` here therefore means the client reached Raindrop by `localhost`
  from somewhere else, or by a name that resolves to loopback on the server. Any other unreachable address
  is `LIVEKIT_NODE_IP`.

How long the session lasted tells two causes apart:

- About 100 ms, with `reason: SIGNAL_SOURCE_CLOSE`: the client tore its own socket down, normally to start a
  full reconnect after its peer connection failed immediately.
- About 10 s, with `reason: CLIENT_REQUEST_LEAVE`: the LiveKit SDK gave up on the peer connection and left.

A client that cannot reach the media ports at all produces the second repeatedly, with the first in front of
each attempt.

## Seams for plugins

| Seam | Default | Registered with |
|---|---|---|
| `IVoiceTransport` | `UnavailableVoiceTransport`, or `LiveKitVoiceTransport` via `AddRaindropLiveKit` | `TryAddSingleton`; register yours before `AddRaindropServer` |
| `IVoiceSignalRelay` | `LiveKitSignalRelay` | `TryAddEnumerable`; optional, only for transports whose clients connect through Raindrop |
| `IVoiceSignalMonitor` | `VoiceService` | `TryAddSingleton`; a relay reports signalling connections opening and closing to it |
| `IVoiceStateStore` | `InMemoryVoiceStateStore` | `TryAddSingleton` |
| `IVoiceMuteStore` | `RelationalVoiceMuteStore`, from the database driver | `IDatabaseDriver.CreateVoiceMuteStore` |
| `IVoiceJoinPolicy` | none | `TryAddEnumerable`; each one can refuse a join by throwing an `ApiException` |
| `IStartupCheck` | `LiveKitStartupCheck`, when LiveKit is the transport | `AddStartupCheck<T>()`; confirms before the server listens that a transport's settings describe something real |
| `voice.*` events | `VoiceEvents` | ordinary `IServerEventHandler<VoiceParticipant>` / `<VoiceLeftEvent>` subscribers |

## Related

- [Channels](channels.md): `IChannelModule` and the channel lifecycle
- [Events](events.md): `voice.state` and `voice.left`
- [Roles & permissions](roles-and-permissions.md): `connect`, `speak`, `mute_members`, rollouts
- [Configuration](configuration.md): the `voice` section
