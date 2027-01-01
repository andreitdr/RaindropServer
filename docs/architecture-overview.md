# Architecture overview

This page describes how RaindropServer is put together: the projects in the solution, the folders of the
library, what happens at startup and shutdown, and how the server relates to the other Raindrop repositories.

## Contents

- [Solution layout](#solution-layout)
- [The decentralisation principle](#the-decentralisation-principle)
- [Where the rules live](#where-the-rules-live)
- [Library folder structure](#library-folder-structure)
- [Running the server](#running-the-server)
  - [Startup sequence](#startup-sequence)
  - [Shutdown](#shutdown)
- [Where the other three projects fit](#where-the-other-three-projects-fit)

## Solution layout

RaindropServer is a `.sln` of eleven projects, all targeting `net10.0`. It is built next to a sibling checkout
of [RaindropProto](../../RaindropProto/README.md), which holds the wire protocol.

| Project | Role |
|---|---|
| [`RaindropServer/`](../RaindropServer/) | The library: the domain and the host. It knows no transport |
| [`RaindropServer.Grpc/`](../RaindropServer.Grpc/) | The transport: every `raindrop.v1` service |
| [`RaindropServer.Data.Sqlite/`](../RaindropServer.Data.Sqlite/) | Database module: the SQLite driver |
| [`RaindropServer.Data.Postgres/`](../RaindropServer.Data.Postgres/) | Database module: the PostgreSQL driver |
| [`RaindropServer.Data.SqlServer/`](../RaindropServer.Data.SqlServer/) | Database module: the SQL Server driver |
| [`RaindropServer.Voice.LiveKit/`](../RaindropServer.Voice.LiveKit/) | Media module: carries voice calls on a LiveKit sidecar |
| [`RaindropServer.Dashboard/`](../RaindropServer.Dashboard/) | The owner's web dashboard, on a port of its own |
| [`ServerCli/`](../ServerCli/) | The executable everyone runs |
| [`PushGateway/`](../PushGateway/) | A separate small service that forwards pushes to phones |
| [`RaindropServer.Tests/`](../RaindropServer.Tests/) | xUnit tests for the server |
| [`PushGateway.Tests/`](../PushGateway.Tests/) | xUnit tests for the gateway, hosting it in memory with fake APNs and FCM handlers |

**The library** hosts an ASP.NET Core app on a background thread. It owns the domain layer: users, sessions, the
member roster and presence, roles and permissions, channels and their messages, notifications, events, and the
database abstraction. It has no gRPC or protobuf in it, and no package for either.

**The transport** compiles `../RaindropProto/raindrop/v1/*.proto` and implements every service as a thin layer
over the library. It also holds the interceptor (sessions, rate limits, error statuses) and the event stream.
See [gRPC services](grpc-services.md).

**Each database module** is a separate assembly holding one `IDatabaseDriver` implementation and the client
library for that database. See [Database modules](database-modules.md).

**The media module** holds the LiveKit tokens, the room API (binary Twirp, over LiveKit's RoomService messages
vendored in `Protos/`) and the signalling relay. It is idle unless `voice.provider` names it. See
[Voice](voice.md).

**The dashboard** shows status, resource use, the machine or container, clients and accounts. The owner can also
recover an account, manage roles, remove members, make invites and review reported messages there. It has its own
sign-in, is never reachable on the client port, and is idle unless `dashboard.enabled`. See
[Owner dashboard](dashboard.md).

**`ServerCli`** reads `raindrop.json`, enables one database module, registers the domain and the gRPC transport,
starts the server, and hosts the owner's console. It has three commands that do something else and exit:

- `ServerCli probe <url>` asks a running server for its handshake.
- `ServerCli check` validates the configuration and runs the startup checks.
- `ServerCli migrate --script` prints the pending schema migrations as SQL.

**`PushGateway`** is a small, stateless service on the server owner's own domain, named in the server's setup.
It holds the APNs and FCM credentials of the app the owner's members install, and forwards the encrypted pushes
the server sends it. It does not reference the library. See [Push gateway](push-gateway.md).

**The server tests** cover the library and the CLI's wiring (services, stores, configuration, attachments,
identity and MLS framing). In `GrpcTests.cs` and others they also run the whole server in memory, called through
a real gRPC client. They run on SQLite, so they need no database server. With `RAINDROP_TEST_POSTGRES` or
`RAINDROP_TEST_SQLSERVER` set, the store tests also run on PostgreSQL and SQL Server, as they do in CI. See
[CI & releases](ci-and-releases.md).

## The decentralisation principle

Every Raindrop server is independent, and a client holds a separate GUID per server. Nothing in the codebase may
assume another server exists. There is no cross-server directory, no federation and no shared identity.

Every server starts out identical, because every owner runs the same CLI. What makes one server different from
another is its address, its users, and implicitly its database and its plugins.

## Where the rules live

The protocol every server speaks is not in this repository. It is in RaindropProto, shared with the client, so
the two cannot disagree about a field. The library holds every rule, and `RaindropServer.Grpc` only translates
between that protocol and the library's own records.

## Library folder structure

```
RaindropServer/
  ApiException.cs                 the exception every refusal is thrown as (a kind and a code)
  IRouteContributor.cs            how a transport or module maps its routes onto ServerHost
  ServerHost.cs / ServerHostOptions.cs / ServerListener.cs
  ServerIdentity.cs / ServerBuildInfo.cs
  ServiceCollectionExtensions.cs  AddRaindropServer and friends (DI wiring)
  Attachments/                    encrypted files: uploads, storage, policy, cleanup, previews
  Channels/                       channel domain shared by every channel type, categories, direct channels
    Text/                         text channels: messages, updates, pins, typing, disappearing messages,
                                  reports
    Voice/                        voice channels: calls, IVoiceTransport, reconciliation, and
                                  VoiceSignalRoutes, the relay route
  Configuration/                  IStartupCheck, the configuration report, option names
  Data/                           IDatabaseDriver contract, registry
    Migrations/                   the numbered schema migrations
    Relational/                   the Relational* store family
  E2ee/                           devices, certificates, sign-in with a device key, the identity vault,
                                  recovery, the pairing relay, the MLS delivery service
  Events/                         IEventPublisher, the connection registry, IEventEncoder,
                                  IServerEventHandler (push); no transport
  Members/                        the roster, presence (online while a visible event stream is open),
                                  profiles, kicks, bans and invites
  Notifications/                  read markers, mutes, push targets, the push dispatcher and gateway client
  Roles/                          permissions and role management
  Security/                       TLS certificates, the server identity key, Ed25519 signatures, TOTP,
                                  file permissions, rate limits, the caller address
  Users/                          accounts, sessions, erasure listeners, retention cleanup
```

`RaindropServer.Grpc/` is laid out as `Services/` (one class per `raindrop.v1` service), `Mapping/` (records ⇄
protobuf), `Events/` (`ProtobufEventEncoder`, `GrpcEventConnection`), `RaindropInterceptor` and
`RateLimitPolicies`.

## Running the server

### Startup sequence

`ServerCli/Program.cs` wires everything up in a fixed order. Failures here are mostly an owner's typos: a bad
permission name, an unreachable database, a missing certificate. So each step reports its errors as short
messages and not as a stack trace.

1. **Load and validate the configuration.** `ServerConfig.Load()` reads `raindrop.json` next to the executable
   and applies the `RAINDROP_*` environment variables. Everything wrong is reported at once. See
   [Configuration](configuration.md).
2. **Configure services.** When `voice.provider` is `livekit`, `AddRaindropLiveKit(...)` registers the media
   transport first, because the voice subsystem only fills one in when none is registered. Then
   `AddRaindropServer(...)` registers the domain and `AddRaindropGrpc()` the transport that serves it.
3. **Enable the database and create missing tables.** `AddRaindropDatabase(...)`, then
   `InitializeRaindropDatabaseAsync()`, which also applies pending
   [schema migrations](database-modules.md#schema-migrations), seeds the two built-in roles and applies pending
   [permission rollouts](roles-and-permissions.md#permission-rollouts). This is done before the server listens,
   so the first call can never arrive without a schema, and the roles exist before anyone can register.
4. **Load or generate the TLS certificate and the server identity key.** See
   [Transport security](transport-security.md). When `dashboard.enabled` is set, `AddRaindropDashboard(...)`
   registers the [owner dashboard](dashboard.md) here, and its listener is added to
   `ServerHostOptions.Listeners` so the host opens its port too. The real `ServerIdentity`, with the
   capabilities this server advertises, is registered last.
5. **Run the startup checks.** `ServerHostOptions.Validate` looks at the addresses and the certificate, and
   `RunRaindropStartupChecksAsync` runs what only asking can answer, such as whether LiveKit accepts this
   server's key.
6. **Start the server on a background thread.** `ServerHost.Start(services, hostOptions)` runs ASP.NET Core
   inside `Task.Run`, and the CLI waits until the port is bound.
7. **Run the owner's console** until `quit`, Ctrl-C (`SIGINT`) or `SIGTERM`. See
   [Configuration](configuration.md#the-owner-console) for the commands. With no console attached (a container
   without a TTY), only a signal stops the process. The host handles both signals itself, and the console follows
   its `ApplicationStopping`.

`ServerHost` is `IAsyncDisposable` and exposes `Services`. The console, and anything else run alongside it, acts
through the same service instances the gRPC services use and does not write behind the running server's back.

[gRPC services & DI wiring](grpc-services.md#di-registration-surface) describes what each `AddRaindrop…` method
registers.

### Shutdown

Shutdown is bounded by `ServerHostOptions.ShutdownTimeout`, five seconds by default where the ASP.NET Core host
usually takes up to thirty. This matters for Docker. `docker stop` gives a container ten seconds to exit before
it sends `SIGKILL`, so a server that took the full thirty seconds to drain a connection would be killed before
it finished shutting down.

On the way down, `VoiceMaintenanceService` ends every voice call, best-effort and within three seconds of that
budget. At startup it ends any call a previous process left running on the media server. Every session died with
that process, so nothing in those calls can be adopted.

## Where the other three projects fit

This server is one of four repositories (see the [docs index](README.md#the-four-raindrop-projects)).

- **[RaindropProto](../../RaindropProto/README.md)** is the protocol, compiled by `RaindropServer.Grpc` on every
  build. A change to a request or response is a change there, regenerated by both sides.
- **[RaindropCrypto](../../RaindropCrypto/docs/architecture-overview.md)** is never referenced by this solution.
  There is no Rust in the build and no crypto library to link. What the two share is a set of byte formats
  ([wire contracts](../../RaindropCrypto/docs/wire-contracts.md)) that this server parses only as far as it must.
  It verifies device certificates and frame-checks `MLSMessage` wrappers (`E2ee/MlsFraming.cs`), and it never
  decrypts.
- **[RaindropClient](../../RaindropClient/docs/network-layer.md)** is the only client. It generates Rust from the
  same protos, so the two cannot disagree about a field, but they can disagree about meaning. A change in
  behaviour here means a matching change there, and in both docs folders.
