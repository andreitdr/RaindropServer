# gRPC services & DI wiring

Every client talks to this server over gRPC: HTTP/2 inside TLS 1.3, with protobuf messages defined in the
sibling [RaindropProto](../../RaindropProto/README.md) repository (package `raindrop.v1`). This page covers
the services, how calls are authenticated, refused and limited, and the methods that register it all.

There is no REST API for clients and no JSON on the wire. The one route clients use that is not gRPC is the
[voice signalling relay](#the-one-route-that-is-not-grpc).

## Contents

- [Where things live](#where-things-live)
- [The services](#the-services)
- [What happens to a call](#what-happens-to-a-call)
  - [Authentication](#authentication)
  - [Errors](#errors)
  - [Ids and absent values](#ids-and-absent-values)
  - [Limits](#limits)
  - [Rate limits](#rate-limits)
- [Routes and listeners](#routes-and-listeners)
  - [`IRouteContributor`](#iroutecontributor)
  - [The one route that is not gRPC](#the-one-route-that-is-not-grpc)
  - [Extra listeners](#extra-listeners)
- [DI registration surface](#di-registration-surface)
  - [`AddRaindropServer(…)`](#addraindropserver)
  - [`AddRaindropGrpc()`](#addraindropgrpc)
  - [`AddRaindropRateLimits(configure?)`](#addraindropratelimitsconfigure)
  - [`AddRaindropEvents(configure?)`](#addraindropeventsconfigure)
  - [`AddServerEventHandler<T, THandler>()`](#addservereventhandlert-thandler)
  - [`AddRaindropUsers(configure?)`](#addraindropusersconfigure)
  - [`AddRaindropRoles(configure?)`](#addraindroprolesconfigure)
  - [`AddRaindropMembers()`](#addraindropmembers)
  - [`AddRaindropAttachments(configure?)`](#addraindropattachmentsconfigure)
  - [`AddRaindropChannels(configure?)`](#addraindropchannelsconfigure)
  - [`AddRaindropVoice(configure?)`](#addraindropvoiceconfigure)
  - [`AddRaindropE2ee(configure?)`](#addraindrope2eeconfigure)
  - [`AddRaindropNotifications(configure?)`](#addraindropnotificationsconfigure)
  - [`AddRaindropDashboard(options)`](#addraindropdashboardoptions)
  - [`AddRaindropDatabase(options)`](#addraindropdatabaseoptions)
- [Starting the server](#starting-the-server)
  - [`InitializeRaindropDatabaseAsync()`](#initializeraindropdatabaseasync)
  - [`AddStartupCheck<T>()` and `RunRaindropStartupChecksAsync()`](#addstartupcheckt-and-runraindropstartupchecksasync)
  - [`ServerHost.Start` and `ServerHost.Build`](#serverhoststart-and-serverhostbuild)
- [Trying it by hand](#trying-it-by-hand)

## Where things live

| Piece | Where |
|---|---|
| The protocol: every service, message and enum | `../RaindropProto/raindrop/v1/*.proto`, a sibling checkout |
| Generated C# (`RaindropServer.Grpc.Protocol`) | built from those files by `Grpc.Tools` on every `dotnet build`, client and server code both (`GrpcServices="Both"`), into `obj/`, never committed |
| The services that implement them | [`RaindropServer.Grpc/Services/`](../RaindropServer.Grpc/Services/) |
| Domain records ⇄ protobuf | [`RaindropServer.Grpc/Mapping/`](../RaindropServer.Grpc/Mapping/) (`Wire` for scalars, `ToWire` for records) |
| Authentication and error mapping | [`RaindropInterceptor`](../RaindropServer.Grpc/RaindropInterceptor.cs) |
| Which rate limit each method uses | [`RateLimitPolicies`](../RaindropServer.Grpc/RateLimitPolicies.cs) |
| The event stream transport | [`RaindropServer.Grpc/Events/`](../RaindropServer.Grpc/Events/) |
| Every rule | the library, `RaindropServer/` |

The services are thin on purpose. Each RPC reads its request, calls the library service that owns the rule
(`UserService`, `RoleService`, `TextChannelService`, `MlsDeliveryService`, …), and maps the record it
returns. The library's contract records (`Users/Contracts.cs`, `Channels/ChannelContracts.cs`, …) are not
protobuf types. They are what the domain returns, and the console uses them too. The library never
references the generated code, and `RaindropServer.csproj` has no gRPC or protobuf package at all.

`RaindropServer.Grpc` reads the protos from `../../RaindropProto`, relative to itself. CI checks that
repository out beside this one, and the Docker build receives it as a second build context (see
[Local development & Docker](local-development-and-docker.md)).

## The services

All are in package `raindrop.v1`. Every RPC needs `authorization: Bearer <token>` metadata unless it is
marked anonymous.

| Service (`.proto`) | RPCs | Covered in |
|---|---|---|
| `ServerService` (`server.proto`) | `GetServerInfo` *(anonymous)* | [Transport security](transport-security.md) |
| `UserService` (`users.proto`) | `GetUserStatus`, `CheckUsername`, `BeginAuth`, `CompleteAuth`, `RequestRecovery` *(all anonymous)*, `Logout`, `GetMe`, `LookupUser`, `ChangeUsername`, `LeaveServer` | [Users](users.md#user-api) |
| `MemberService` (`members.proto`) | `ListMembers`, `RemoveMember`, `UnbanMember`, `ListBans`, `CreateInvite`, `ListInvites`, `RevokeInvite`, `SetProfile`, `GetProfiles` | [Members](members.md#member-api) |
| `RoleService` (`roles.proto`) | `ListRoles`, `GetMyRoles`, `ListPermissions`, `GetRole`, `CreateRole`, `UpdateRole`, `DeleteRole`, `GetMemberRoles`, `AssignRole`, `UnassignRole` | [Roles & permissions](roles-and-permissions.md#role-api) |
| `ChannelService` (`channels.proto`) | `ListChannels`, `GetChannel`, `CreateChannel`, `RenameChannel`, `DeleteChannel`, `SetChannelTopic`, `ArrangeChannels`, `CreateCategory`, `RenameCategory`, `DeleteCategory`, `OpenDirect`, `BlockMember`, `UnblockMember`, `ListBlocked`, `SetDisappearingMessages` | [Channels](channels.md#channel-api) |
| `TextChannelService` (`text.proto`) | `SendMessage`, `SendEncryptedMessage`, `GetHistory`, `DeleteMessage`, `SendMessageUpdate`, `DeleteMessageUpdate`, `ListMessageUpdates`, `NotifyTyping`, `ReportMessage`, `PinMessage`, `UnpinMessage`, `ListPins`, `ListReports`, `ResolveReport` | [Messages](messages.md#message-api) |
| `VoiceService` (`voice.proto`) | `GetVoiceStatus`, `JoinVoice`, `LeaveVoice`, `SetVoiceSelfState`, `MuteVoiceMember` | [Voice](voice.md#voice-api) |
| `DeviceService` (`devices.proto`) | see below | [E2EE](e2ee.md#api) |
| `DeliveryService` (`delivery.proto`) | `CreateGroup`, `GetGroupState`, `SubmitCommit`, `PutGroupInfo`, `SyncGroup`, `GetGroupRoster`, `UploadKeyPackages`, `ClaimKeyPackages`, `GetKeyPackageCount`, `ListWelcomes`, `AckWelcomes`, `GetGroupGeneration`, `ResetGroup`, `ListGroupResets`, `BanFromGroup`, `UnbanFromGroup`, `ListGroupBans` | [E2EE](e2ee.md#api) |
| `AttachmentService` (`attachments.proto`) | `GetAttachmentPolicy`, `CreateUpload`, `Upload` *(client stream)*, `GetUploadStatus`, `CompleteUpload`, `CancelUpload`, `Download` *(server stream)* | [Attachments](attachments.md#attachment-api) |
| `NotificationService` (`notifications.proto`) | `GetNotificationState`, `MarkChannelRead`, `MarkServerRead`, `SetMute`, `RegisterPushTarget`, `UnregisterPushTarget` | [Notifications](notifications.md#notification-api) |
| `EventService` (`events.proto`) | `Connect` *(bidirectional stream)* | [Events](events.md) |

`DeviceService` groups several things:

- Devices and sessions: `RegisterDevice`, `ListDevices`, `RevokeDevice`, `CreateSessionChallenge`,
  `BindSession`
- The identity vault: `PutIdentityVault`, `GetIdentityVault`, `GetSealedRoot` *(anonymous)*
- The recovery authority: `PutRecoveryAuthority`, `RotateRecoveryAuthority`, `GetRecoveryAuthorityStatus`,
  `GetRecoveryAuthority` *(anonymous)*
- The authenticator: `EnrollAuthenticator`, `DisableAuthenticator`, `GetAuthenticatorStatus`
- The recovery wait: `GetRecoveryStatus`, `CancelRecovery`
- Pairing: `StartPairing` *(anonymous)*, `GetPairingOffer`, `ApprovePairing`, `TakePairingApproval`
  *(anonymous)*

## What happens to a call

### Authentication

[`RaindropInterceptor`](../RaindropServer.Grpc/RaindropInterceptor.cs) runs around every call of every shape
(unary, client, server and duplex streaming). It reads `authorization: Bearer <token>` and resolves it
through `ISessionStore.TryValidate`, which also slides the session:

- No token gives `UNAUTHENTICATED` with reason `missing_token`.
- An unknown or lapsed token gives `invalid_session`.
- Once the caller is resolved, the account's rate limit is applied: one token from the bucket for the
  method's class (see [Rate limits](#rate-limits)).
- Only then does the handler run, and it reads the session with `context.Session()`.

A method marked `[AllowAnonymous]` skips all of this. The interceptor reads the attribute from the endpoint
metadata ASP.NET Core attaches to each gRPC method, so the marker sits on the override itself. Ten RPCs
carry it:

- `GetServerInfo` (the handshake), `GetUserStatus` and `CheckUsername`
- `BeginAuth`, `CompleteAuth` and `RequestRecovery`, for signing in with a device key
- `GetSealedRoot`, `GetRecoveryAuthority`, `StartPairing` and `TakePairingApproval`, for a device that has no
  account yet and is recovering one, replacing its identity or being paired

### Errors

Services and the library signal failure by throwing [`ApiException`](../RaindropServer/ApiException.cs), for
example `ApiException.Conflict("username_taken", …)`. The exception's `ApiErrorKind` decides the gRPC
status, and its code becomes the `google.rpc.ErrorInfo.reason` in the `grpc-status-details-bin` trailer
(domain `raindrop`). Clients branch on the reason, never on the status.

| Factory on `ApiException` | gRPC status |
|---|---|
| `BadRequest` | `INVALID_ARGUMENT` |
| `Unauthorized` | `UNAUTHENTICATED` |
| `Forbidden` | `PERMISSION_DENIED` |
| `NotFound` | `NOT_FOUND` |
| `Conflict` | `FAILED_PRECONDITION` |
| `TooLarge`, `RateLimited` | `RESOURCE_EXHAUSTED` |
| `ServiceUnavailable` (kind `Unavailable`) | `UNAVAILABLE` |
| anything that is not an `ApiException` | `INTERNAL`, reason `internal_error` |

An `ApiException` can also carry `Metadata` and `RetryAfter`. The interceptor puts the metadata into
`ErrorInfo.metadata` and, when `RetryAfter` is set, adds a `google.rpc.RetryInfo` detail (`retry_delay`)
next to the `ErrorInfo`. The two [rate limits](#rate-limits) use it to say how long to wait. One `rate_limited`
refusal has no `RetryInfo`: `ResetGroup`, when a member who is not a manager resets the same channel's group again
within `E2eeOptions.GroupResetCooldown`. Clients must not count on it being there.

The interceptor logs an unexpected exception to the server's console, and the client gets only the generic
message. Every reason the server produces is listed in
[RaindropProto's errors page](../../RaindropProto/docs/errors.md).

### Ids and absent values

Ids arrive as strings, and [`Wire.Id`](../RaindropServer.Grpc/Mapping/Wire.cs) reads them:

- A malformed id is refused as `invalid_payload`, naming the field.
- An empty id becomes `Guid.Empty`, which the domain refuses with the code it uses for a missing one
  (`invalid_user_id`, `channel_not_found`, …).

proto3 cannot send null, so an optional value is absent on the wire. Where absent and empty mean different
things, the protocol uses `optional` or a wrapper message, and the services map that back to null. Examples:

- `UpdateRoleRequest.permissions`
- `ReportMessageRequest.attested_files`, which selects the v2 attestation
- `AttachmentPolicy.allowed_extensions`

### Limits

`AddRaindropGrpc` sets the largest message either side may send to 1 MiB
(`GrpcServiceCollectionExtensions.MaximumMessageBytes`). Attachment frames are
`AttachmentGrpcService.FrameBytes` (256 KiB).

### Rate limits

Two general limits apply, and both answer `rate_limited` (`RESOURCE_EXHAUSTED`) with a `RetryInfo`. The numbers
are the [`rateLimits`](configuration.md#ratelimits) section of `raindrop.json`. `ResetGroup` has a cooldown of its
own, which answers `rate_limited` without one (see [Errors](#errors)).

**Signed-in calls are limited per account.** `AccountRateLimiter` keeps a token bucket per (account, policy
class) in memory, refilled lazily from `TimeProvider`. Full idle buckets are swept every 5 minutes. All of an
account's devices and sessions share one allowance, and signing in again does not refill it.
[`RateLimitPolicies`](../RaindropServer.Grpc/RateLimitPolicies.cs) maps each full method name to a class:

| Class | Methods |
|---|---|
| `messages` | `SendMessage`, `SendEncryptedMessage`, `SendMessageUpdate`, `DeleteMessageUpdate`, `DeleteMessage`, `ReportMessage`, `PinMessage`, `UnpinMessage` |
| `uploads` | `CreateUpload`, `Upload` |
| `changes` | see below |
| `default` | every other signed-in call |

A stream counts once. An upload that resumes therefore costs one call, and `EventService.Connect` costs one
per stream.

The `changes` class holds:

- channels: `CreateChannel`, `RenameChannel`, `DeleteChannel`, `SetChannelTopic`, `ArrangeChannels`,
  `CreateCategory`, `RenameCategory`, `DeleteCategory`, `OpenDirect`, `BlockMember`, `UnblockMember`,
  `SetDisappearingMessages`
- roles: `CreateRole`, `UpdateRole`, `DeleteRole`, `AssignRole`, `UnassignRole`
- members: `RemoveMember`, `UnbanMember`, `CreateInvite`, `RevokeInvite`, `SetProfile`
- `ResolveReport` and `ChangeUsername`

The message is "You are doing that too often. Wait N second(s) and try again."

**Anonymous calls are limited per address.** `RequestThrottle` allows 60 a minute per remote address
(`anonymousRequestsPerMinute`) across `BeginAuth`, `CompleteAuth`, `RequestRecovery`, `GetSealedRoot`,
`GetRecoveryAuthority`, `StartPairing`, `CheckUsername` and `GetUserStatus`. `GetServerInfo` (the handshake)
is not counted, and neither is `TakePairingApproval`, which clients poll. An IPv6 caller is counted by its
/64 and an IPv4-mapped address as IPv4 (`Security/CallerAddress`).

## Routes and listeners

### `IRouteContributor`

[`ServerHost`](../RaindropServer/ServerHost.cs) knows nothing about any transport. It maps every registered
[`IRouteContributor`](../RaindropServer/IRouteContributor.cs). There are three today:

- `AddRaindropGrpc`'s, which maps the services
- `AddRaindropVoice`'s, `VoiceSignalRoutes`
- `AddRaindropDashboard`'s, the [owner dashboard](dashboard.md)

A plugin that serves something of its own registers one more with `TryAddEnumerable`.

### The one route that is not gRPC

`/api/channels/voice/signal/{path}` carries LiveKit's own signalling protocol, a WebSocket with LiveKit's
protobuf inside. LiveKit's client SDK speaks it, and Raindrop relays it
([Voice](voice.md#the-signalling-relay)). [`VoiceSignalRoutes`](../RaindropServer/Channels/Voice/VoiceSignalRoutes.cs)
maps it only when a transport registers an `IVoiceSignalRelay`.

It is also why Kestrel still speaks HTTP/1.1 next to HTTP/2: the client opens that WebSocket over HTTP/1.1. ALPN
picks per connection.

### Extra listeners

Something that is not for clients gets a port of its own, as the dashboard does. A
[`ServerListener`](../RaindropServer/ServerListener.cs) in `ServerHostOptions.Listeners` has a name, an https
URL, and a test for which remote addresses it accepts. `ServerHost` listens on it with the same certificate
and closes connections from refused addresses before the TLS handshake.

Endpoints are scoped by port. One carrying `ListenerScope(name)` answers on that listener's port only, and
nothing else answers there, so gRPC is 404 on the dashboard's port and the dashboard is 404 on the client
port.

## DI registration surface

The domain is registered in
[`ServiceCollectionExtensions.cs`](../RaindropServer/ServiceCollectionExtensions.cs), and the transport in
[`GrpcServiceCollectionExtensions.cs`](../RaindropServer.Grpc/GrpcServiceCollectionExtensions.cs).

The defaults are added with `TryAdd*`, so a service registered before these methods run wins. That is how a
host swaps in a custom `IPermissionResolver` or `IPresenceTracker` before calling the umbrella method.

### `AddRaindropServer(…)`

The umbrella call for the domain. All its parameters are optional: `configureUsers`, `configureChannels`,
`configureRoles`, `configureEvents`, `configureVoice`, `configureAttachments`, `configureE2ee`,
`configureNotifications` and `configureRateLimits`. It registers, in order:

1. routing
2. `AddRaindropRateLimits` and `AddRaindropEvents`
3. `AddRaindropUsers`, `AddRaindropRoles` and `AddRaindropMembers`
4. `AddRaindropAttachments` and `AddRaindropChannels`
5. `AddRaindropVoice` and `AddRaindropE2ee`
6. `AddRaindropNotifications`

Attachments go before channels because text channels fill in a refusing `IMessageAttachments` when nothing
registered one first. This call registers no transport, and a database module still has to be enabled
separately.

### `AddRaindropGrpc()`

Serves the domain over gRPC. Call it after `AddRaindropServer`. It registers:

- `AddGrpc`, with `RaindropInterceptor` and the 1 MiB message limits
- the `ProtobufEventEncoder`
- the route contributor that maps every service

### `AddRaindropRateLimits(configure?)`

Registers `RateLimitOptions` and `AccountRateLimiter`, the limit on signed-in calls. The per-address
`RequestThrottle` comes from `AddRaindropE2ee`. See [Rate limits](#rate-limits).

### `AddRaindropEvents(configure?)`

Every subsystem that publishes calls this itself, so each still works when registered on its own. It
registers:

- `EventOptions`
- one `EventHub` behind both `IEventPublisher` and `IEventConnectionRegistry`, and also as an
  `ISessionListener`, so it closes streams whose session is revoked
- a placeholder `ServerIdentity` (protocol version, no fingerprint), which `ServerCli/Program.cs` replaces
  with the real one once the certificate is loaded

See [Events](events.md#architecture-and-the-seams-for-plugins).

### `AddServerEventHandler<T, THandler>()`

Registers in-process code to run for every event whose payload is `T`. A plugin uses this hook to react to
what happens on the server. See [Events](events.md).

### `AddRaindropUsers(configure?)`

Registers:

- `UserOptions` and `TimeProvider.System`
- `IPasswordHasher` (`Pbkdf2PasswordHasher`), used only by the owner dashboard's own sign-in
- `ISessionStore` (`InMemorySessionStore`)
- `UserService`
- `RetentionCleanupService` and `SessionSweepService`, as hosted services

See [Users](users.md).

### `AddRaindropRoles(configure?)`

Registers:

- `RoleOptions` and `RolePermissionCache`
- `IPermissionResolver` (`RolePermissionResolver`)
- `RoleService`
- `OwnerClaim` as an `IRegistrationListener`, which gives the first member the owner role
- `OwnerLeaveGuard` as an `ILeaveGuard`, which stops the only owner from erasing their account
- `ErasedAccountRoles` as an `IAdmissionPolicy`, which clears the roles an erased account left when its id
  registers again

The built-in roles are not created here. They are rows and not DI registrations, and
`InitializeRaindropDatabaseAsync` seeds them later. See [Roles & permissions](roles-and-permissions.md).

### `AddRaindropMembers()`

Registers:

- `IPresenceTracker` (`StreamPresenceTracker`: online while a visible event stream is open)
- `MemberService`, `MemberProfileService` and `ModerationService`
- `ModerationAdmission`, the default `IAdmissionPolicy`
- `ErasedMemberProfileCleanup` as an `IErasureListener`, which deletes the profile of an erased account
- `PresenceBroadcaster`, as both an `ISessionListener` and an `IEventStreamListener`

See [Members](members.md).

### `AddRaindropAttachments(configure?)`

Registers:

- `AttachmentOptions`
- `AttachmentService`, also as the `IMessageAttachments` text channels use
- the default `IAttachmentStorage` (`LocalFolderAttachmentStorage`)
- `ConfiguredAttachmentPolicy` and `AttachmentDeletionListener`, both with `TryAddEnumerable`
- `AttachmentMaintenanceService` and `AttachmentStorageStartupCheck`

It then calls `AddRaindropChannels()`. Register a different storage, or an `IMessageAttachments` of your
own, before it runs. See [Attachments](attachments.md#seams-for-plugins).

### `AddRaindropChannels(configure?)`

Registers what every channel shares:

- `ChannelOptions` and `ChannelService`
- `ChannelLayoutService`, for order, categories and topics
- `DirectMessageService`

And for text channels:

- `TextChannelModule` as an `IChannelModule`, plus `TextChannelService`
- `MessageReportService`, and `ReportFileKeySweeper`, the hourly hosted service that erases the keys of
  reported files
- `MessageUpdateService`, `TypingService` and `MessagePinService`
- `DisappearingMessageService`, and `DisappearingMessageSweeper`, the hosted service that removes expired
  messages
- three `IMessageDeletionListener`s, added with `TryAddEnumerable` so plugin listeners run beside them:
  `ArchivingMessageDeletionListener`, `MessageUpdateDeletionListener` and `MessagePinDeletionListener`. See
  [Messages](messages.md#the-deleted-message-archive).
- `NoMessageAttachments`, which refuses every file, when nothing registered an `IMessageAttachments` first

It also calls `AddRaindropRoles()`, because channels own no permission rules of their own (see
[Channels](channels.md#permissions)). A new channel type gets its own `IChannelModule` registration, and
`ChannelService` is not edited.

### `AddRaindropVoice(configure?)`

Registers:

- `VoiceOptions`
- the voice channel module (`VoiceChannelModule`)
- `VoiceService`, also as the `IVoiceSignalMonitor`
- the in-memory `IVoiceStateStore`
- the `VoiceWorkQueue`, and `VoiceMaintenanceService`, the hosted service that reconciles calls with the
  media server
- the listeners that keep calls in step with sessions and roles
- `VoiceSignalRoutes`

`IVoiceTransport` falls back to `UnavailableVoiceTransport`, which refuses every join. Register a real one
before this runs: `AddRaindropLiveKit(configure)`, from the `RaindropServer.Voice.LiveKit` assembly, registers
LiveKit's transport, its signalling relay and `LiveKitStartupCheck`. See [Voice](voice.md#seams-for-plugins).

### `AddRaindropE2ee(configure?)`

Registers the server's side of end-to-end encryption:

- `E2eeOptions`
- `DeviceService`, `DeviceAuthService`, `AccountSecurityService` and `AccountClaimService`
- `AccountGate`, the lock that keeps sign-in and identity changes on one account from overlapping
- `IPairingRelay` (`InMemoryPairingRelay`)
- `RequestThrottle`, the per-address limit on anonymous calls
- `ErasedMemberCleanup` as an `IErasureListener`
- `MlsDeliveryService`, and `IE2eeMembershipPolicy` (`ChannelPermissionMembershipPolicy`)
- `GroupMembershipReconciler`, as an `IDeviceListener` and as the handler of role, member and channel-deleted
  events

It calls `AddRaindropUsers()` and `AddRaindropRoles()` itself. See [E2EE](e2ee.md#seams-for-plugins).

### `AddRaindropNotifications(configure?)`

Registers:

- `NotificationOptions` and `NotificationService`
- `PushDispatcher`, once, as both the `IServerEventHandler<ChannelMessage>` that queues pushes and the hosted
  service that sends them
- the default `IPushGateway` (`HttpPushGateway`); register another before this runs to send pushes somewhere
  else
- `NotificationCleanup`, as the handler for message, channel-deleted and member events and as an
  `IDeviceListener`
- `ReadFloorOnRegistration` as an `IRegistrationListener`
- `PushGatewayStartupCheck`, an `IStartupCheck` that asks the gateway's health when notifications are on with a
  URL

With `NotificationOptions.Enabled` false (the default) the service refuses every call with
`notifications_disabled`, and nothing is stored or pushed. The stores come from the database module, so
`AddRaindropDatabase` must also run. See [Notifications](notifications.md#what-is-registered).

### `AddRaindropDashboard(options)`

From `RaindropServer.Dashboard`. Registers the owner dashboard's services, its route contributor and
`DashboardStartupCheck`, after validating the options. The host also has to add `DashboardOptions.Listener`
to `ServerHostOptions.Listeners`, or the dashboard has no port to answer on. See
[Owner dashboard](dashboard.md).

### `AddRaindropDatabase(options)`

Resolves one `IDatabaseDriver` by name via `DatabaseDriverRegistry`, and registers it and every store it
creates as singletons. Nothing is persisted until this is called. The overload `AddRaindropDatabase(configure)`
takes a callback in place of the options. See [Database modules](database-modules.md).

## Starting the server

### `InitializeRaindropDatabaseAsync()`

In order, it:

1. Drops every table when `DatabaseOptions.WipeOnStartup` is set, which is for development only.
2. Creates any missing tables (`driver.EnsureSchemaAsync`) and applies pending schema migrations
   (`driver.MigrateSchemaAsync`) when `DatabaseOptions.AutoCreateSchema` is set. When it is not, it only reads
   the schema status, and refuses to start if the database is newer than the build or has pending migrations.
3. Seeds the two built-in roles if they don't exist yet, and applies pending permission rollouts
   (`RoleService.EnsureBuiltInRolesAsync`).

Call it before `ServerHost.Start`. It works directly on the registered instances and not through a container,
so the schema and the roles are in place before the first call can arrive. It is deliberately not a hosted
service: a hosted service has no guaranteed ordering against Kestrel, and the very first call to a fresh
server is somebody registering and expecting to own it.

### `AddStartupCheck<T>()` and `RunRaindropStartupChecksAsync()`

`AddStartupCheck<T>()` registers an `IStartupCheck`: something about the configuration that can only be found
out by asking, such as whether LiveKit accepts this server's key. `RunRaindropStartupChecksAsync()` runs every
registered check and returns the `ConfigurationReport` they wrote to. A check that throws is reported as an
error under its name. See [Configuration](configuration.md#startup-validation).

### `ServerHost.Start` and `ServerHost.Build`

`ServerHost.Build(services, hostOptions, configure?)`:

1. copies the service descriptors into a `WebApplication`
2. configures Kestrel (TLS, HTTP/1.1 and HTTP/2 via ALPN; see [Transport security](transport-security.md)),
   listening on `Urls` and every extra listener's URL
3. adds the listener scoping when there are extra listeners, and maps every `IRouteContributor`

`ServerHost.Start(services, hostOptions)` validates the options, builds the application, and starts it on a
background `Task.Run`, so the calling thread stays free for the console loop. It returns an `IAsyncDisposable`
that exposes `Services`, so callers such as the console and the tests act through the same instances the
services use.

The tests call `Build` on its own. The `configure` callback swaps Kestrel for ASP.NET Core's in-memory
`TestServer` (`RaindropServer.Tests/GrpcTests.cs`), so they call the real services through a real gRPC client
without a certificate or a port.

## Trying it by hand

`grpcurl` speaks gRPC from a terminal. The server presents a self-signed certificate, so pass `-insecure`, and
point it at the protos, because the server does not serve reflection:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/server.proto localhost:5001 raindrop.v1.ServerService/GetServerInfo
```

Authenticated calls carry the token as a header:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/members.proto -H "authorization: Bearer <token>" localhost:5001 raindrop.v1.MemberService/ListMembers
```

grpcurl cannot sign in, because `CompleteAuth` needs a signature from a device key. Take the token from a
client, or see `GrpcServer.SignInAsync` in the tests.

`ServerCli probe https://localhost:5001` prints the handshake as `key=value` lines. `deploy.sh` uses it to
read the identity key.
