# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Branches: `internal` first

`internal` is the base branch: all changes go there, and new branches start from it and merge back
into it. Never commit or merge work straight into `main`, which only receives `internal` when
releasing. CI builds `internal` against RaindropProto's `internal`, and `main` against its `main`,
so a change spanning both lands on `internal` in each.

## Documentation wiki

[`docs/`](docs/README.md) is a per-feature documentation wiki for this project, meant to stay current.
**Whenever you change a feature or add a new one — a new RPC, a changed contract, a new
permission, a new database driver, a new config option — update the matching file(s) under `docs/` as
part of that same change**, not as a follow-up. If nothing existing fits, add a new file and link it
from `docs/README.md`.

## Commands

The wire protocol lives in the sibling [RaindropProto](../RaindropProto/CLAUDE.md) repo, which must be
checked out next to this one (`../RaindropProto`): `RaindropServer.Grpc` compiles its `.proto` files on
every build, and the build stops with a message saying so when they are missing.

Build and run (from repo root):

```bash
dotnet build
```

```bash
dotnet run --project ServerCli
```

Tests are in `RaindropServer.Tests` (xUnit):

```bash
dotnet test
```

They cover:
- the whole server in memory, called through a real gRPC client (`GrpcTests.cs`, over ASP.NET Core's
  `TestServer`): who may call what, how a refusal arrives (status + `ErrorInfo.reason`), the event
  stream (ready first, pushed events, resubscribe, presence, `session_ended`, the heartbeat timeout,
  plugin events, hidden streams), and streamed uploads/downloads (frames straddling chunks, resume,
  offsets)
- rate limits (`RateLimitTests.cs`: the token bucket, the four classes, the idle sweep, the method→class
  table, validation), plus the `GrpcTests` cases for a member who posts too fast and for per-address
  limits on the sign-in calls (`GrpcServer.StartAsync` takes `rateLimits` and `e2ee`)
- notifications (`NotificationTests.cs`): read markers and the floor, mutes, the push dispatcher's rules
  and payload against a fake gateway, cleanup, and reading history around a message; plus the new
  `StoreTests` cases for the three notification stores, `FindLatestAsync`, `ReadHistoryAfterAsync` and
  microsecond message times on every database
- kick, ban and invites (`ModerationTests.cs`, over gRPC: a kick ends the stream as `removed_from_server`
  and the others see `member_left` with reason `kicked`; a kick lasts until its end and then signing in again works
  (fake clock); a ban holds until lifted, and an erased account cannot re-register around it; the
  owner / self / more-permissions guards; kick length limits; invite-only flows; withdrawn and expired
  invites; code normalisation), `ModerationStoreTests` (the invite last-use race and ban replacement, on
  every test database), `DeviceAuthTests` (a removed member's device sign-in and new device are refused
  until the door opens, and a refused new account is never written) and the moderation endpoints in
  `DashboardTests` (`GrpcServer.StartAsync` takes `users` and `time`, `RegisterAsync` an `inviteCode`)
- the security cleanup (`SecurityCleanupTests.cs`): an erased account's id comes back only with its own
  identity key, erasing revokes its devices even when retention runs out (`RetentionCleanupService`
  calls the `IErasureListener`s), migration 3 forgets password hashes and key backups, and an IPv6 network
  is one caller in `CallerAddress`. Test servers sign members in with device keys, as the client does:
  `GrpcServer.RegisterAsync` / `SignInAsync` / `SignInAgainAsync`, `GrpcServer.ServerKey`, and
  `StartAsync(withIdentityKey: false)` for a server with no identity key
- the MLS envelope parser and device certificates, against real fixtures from the Rust core
  (`RaindropServer.Tests/Fixtures/*.hex`)
- replacing an identity with the recovery words (`IdentityReplacementTests.cs`): the swap and the lock-out
  of the old devices, refusals that are all alike without the words, a replacement sent twice, the code
  rules (the authenticator, wrong codes counted apart, displaced authenticators for thirty days and at most
  five, none before), the authority set once, a swap that fails part way changing nothing, an erased account keeping its authority, a request
  from a stolen device not landing after the swap, a claim dropping the authority, the store on every
  test database, and a signature the Rust core made (`Fixtures/identity_replacement.hex`, and `Fixtures/authority_rotation.hex` for a rotation)
- Ed25519 (RFC 8032 vectors) and the server identity key
- the stores under real concurrency: racing commits for one epoch, racing key-package claims, history
  paging across plaintext and encrypted messages
- the delivery-service and device-service rules
- group recovery (`GroupRecoveryTests.cs`): generations, resets by report or by a manager, and group bans
- roles (`RoleTests.cs`): unknown permissions kept, who may hand out what, the built-in roles, the dashboard's
  role endpoints
- signing in while the member is removed or leaves (`SignInRaceTests.cs`, part of `DeviceAuthTests`)
- the ICE candidate rewriter (`LiveKitCandidateRewriterTests.cs`)
- attachments: the ciphertext-length contract with the Rust core, the store's claim races, the upload /
  attach / download rules over a real folder, and the v2 attestation bytes against a golden vector
- configuration: what `ServerConfig` makes of a mistyped `raindrop.json`, every component's own
  option validation (TLS cannot be switched off), and `LiveKitStartupCheck` against a stub LiveKit that
  answers however the test says
- the LiveKit room client speaking binary Twirp both ways, and reading Twirp's JSON errors
- message updates (`MessageUpdateTests.cs`): sending, limits, deletion with the message, listing, reporting
  an edit and history paging by size
- reports (`MessageReportTests.cs`): the store on every database, the service rules with the real
  `RolePermissionResolver` (administrator only, direct and deleted-channel reports included, `CountAsync`), migration from before 10 and gRPC end to end
- reported files (`ReportFilesTests.cs`): the store on every database, files kept while a report holds their
  key and keys erased after the retention, who may open one, and a picture with no caption
- typing (`TypingTests.cs`): who may say it, who hears it, the one-per-second limit and the gRPC event
- pinned messages (`MessagePinTests.cs`): who may pin, the limit of 50, unpinning with the message or its
  channel, the `pins.updated` event and the owner's deletion from outside an account
- disappearing messages (`DisappearingMessageTests.cs`): the store on every database, the service rules (allowed
  times, `manage_messages` or, in a direct channel, either member, plaintext refused while a timer is on), the
  sweep and its listeners, and gRPC end to end
- channel order, categories and topics (`ChannelLayoutTests.cs`): the order `ListChannels` gives, topic and
  category rules, arranging, and the per-recipient `channel.layout` event
- direct messages (`DirectMessageTests.cs`): one channel per pair, the reserved name, who may open one, that
  nobody else (the owner included) can list, read, post to or join one, blocks, the switch, and reports
- member profiles (`MemberProfileTests.cs`): the store on every database, the service rules (active members only, the 64 KiB
  limit, empty removes, 12 per request, an erased account's profile removed, a returning member's kept) and gRPC end to
  end, including erasure by leaving and by the retention sweep
- schema migrations (`MigrationTests.cs`, SQLite only, a private temp file per test, because the shared
  Postgres/SQL Server test databases would record made-up versions): the runner, the ledger, rollback,
  the newer-than-this-build refusal, that every table a migration creates is one a reset drops, and that migration 13
  removes erased accounts' profiles and no others

Store tests run on SQLite, and also on PostgreSQL and SQL Server when `RAINDROP_TEST_POSTGRES` or
`RAINDROP_TEST_SQLSERVER` holds a connection string (the docker-compose services will do; CI starts both as service
containers). `TestDatabases.OpenAsync` also runs `MigrateSchemaAsync`, so the real migrations run on
every database under test. End-to-end
tests against a running server, with the real Rust core, are in the client:
`RaindropClient/crates/raindrop_core/tests/`.

Once the CLI is running, exercise it with `grpcurl` (`brew install grpcurl`). Everything is gRPC; the
server presents a self-signed certificate by default, so `-insecure` is needed until you trust it, and
the protos come from `../RaindropProto` because the server serves no reflection:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/server.proto localhost:5001 raindrop.v1.ServerService/GetServerInfo
```

Signing in needs a device key (`BeginAuth`, then `CompleteAuth` with a signature and certificate), so
grpcurl cannot do it by hand: sign in with the client, or see `GrpcServer.SignInAsync` in the tests.
There are no passwords. Authenticated calls carry the token the sign-in returned:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/members.proto -H "authorization: Bearer <token>" localhost:5001 raindrop.v1.MemberService/ListMembers
```

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/channels.proto -H "authorization: Bearer <token>" -d '{"type":"text","name":"general"}' localhost:5001 raindrop.v1.ChannelService/CreateChannel
```

The first UUID to register owns the server, so its token is the one that can make roles:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/roles.proto -H "authorization: Bearer <owner token>" -d '{"name":"Moderator","permissions":["manage_messages","rename_channels"]}' localhost:5001 raindrop.v1.RoleService/CreateRole
```

The event stream is bidirectional; `-d @` reads its frames from stdin:

```bash
(echo '{"heartbeat":{}}'; sleep 30) | grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/events.proto -H "authorization: Bearer <token>" -d @ localhost:5001 raindrop.v1.EventService/Connect
```

`ServerCli probe https://localhost:5001` prints a running server's handshake as `key=value` lines.
`ServerCli check` validates `raindrop.json` and `RAINDROP_*` and runs every startup check (LiveKit,
attachments, dashboard, push gateway) without starting anything, touching the database or the certificate;
exit 0, or 1 on a problem. `ServerCli migrate --script` prints the schema migrations the configured
database has not applied yet, as SQL, and exits (0, or 1 on a problem); it changes nothing.

In the running CLI's console, `drivers` lists the installed database modules, `db` shows the active
one with its schema version and pending migrations, `fingerprint` prints the TLS fingerprint for clients to pin, `roles` lists the server's roles
and what each grants, `grant <user> <role>` and `revoke <user> <role>` change who holds one, `reclaim <user>` issues a
one-time claim code that lets a member who lost everything take their account back with a new identity
(after a `yes`),
`reclaims` lists the claim codes waiting and `reclaim-cancel <user>` withdraws one,
`dashboard` shows where the owner dashboard listens (and its setup code until it is set up),
`dashboard-reset` forgets the dashboard's password and prints a new setup code (after a `yes`),
`events` shows how many clients have the event stream open, `voice` lists who is in which voice call,
`purge-plaintext` deletes every pre-encryption message and the deleted-message archive (after a `yes`),
`kick <user> <time>` (`30m`, `2h`, `3d`, `1w`; after a `yes`), `ban <user> [reason]` (after a `yes`), `unban <user>`
and `bans` remove a member from the server, lift that and list who is out, `invite [uses] [days]` prints a new
invite code (once, it is never shown again), `invites` lists the ones still usable and `invite-revoke <id>`
withdraws one,
`reports [all]` shows the latest reported messages (open ones, or every status with `all`), `report-resolve <id> [note]` and
`report-dismiss <id> [note]` close one (`reports` also lists the extensions of a report's
files), `attachments` shows how many encrypted files are stored and
how much room they take,
and `quit` shuts the server down gracefully. With no console attached (a container started
without a TTY) the server keeps serving until it receives SIGINT/SIGTERM.

Shutdown is bounded by `ServerHostOptions.ShutdownTimeout`, five seconds by default rather than the
host's usual thirty. A connection still draining must not outlast the ten seconds `docker stop`
allows before it resorts to SIGKILL — a server killed mid-stop is one that never ran its graceful
shutdown at all.

Docker: `docker-compose.yml`'s `server` service builds and runs the whole stack (server + Postgres +
LiveKit) — `docker compose up -d server`; it passes `../RaindropProto` as the named build context
`raindrop_proto` (Compose 2.17+). Built directly, `ServerCli/Dockerfile` is built from the repo root as
context since it references `../.dockerignore`, with the protocol as a second context:

```bash
docker build -f ServerCli/Dockerfile --build-context raindrop_proto=../RaindropProto -t raindrop-server .
```

`./deploy.sh test|prod` deploys over SSH (reference: [`docs/deployment.md`](docs/deployment.md)). `test` is for
intermediate builds that are not going to a beta, `prod` is the server people use; each remembers its own host and
`--mode docker|bare` in `deploy.local.env` (`TEST_*`/`PROD_*`). Bare mode publishes `ServerCli` locally,
self-contained, and `deploy-bare-metal.sh` installs it with PostgreSQL and LiveKit as systemd or OpenRC services
(apt, dnf, yum, zypper, pacman, apk), rolling back to the previous build if it does not answer. A new setting or
secret has to be handled in both modes. In docker mode
it exports the committed `HEAD` (or `--ref`) with `git archive`, and RaindropProto's (`--proto-ref`)
beside it, builds the image on the server, restarts `server`, and checks — with `ServerCli probe` run
inside the container — that the server's identity key did not change. `--dry-run` changes nothing, and
deploying an older ref is the rollback. State (`data/`, `.env`) lives outside the build context on the
server: `data/` is never touched, and `.env` is created with generated secrets, then only given the setup's
answers and a new value for a secret that is missing, too short or was published (`PUBLISHED_LIVEKIT_SECRETS`,
hashes of the ones releases shipped). A changed LiveKit pair skips the pre-start LiveKit check, since the
running LiveKit still holds the old one. The script is to become an installer, so a server must never need
`.env` edited by hand. Nothing about the target is built in: the first run asks for host, user and
directory and remembers them in the git-ignored `deploy.local.env` (`--host`/`--user`/`--dir` and
`DEPLOY_*` override). A server setup step (first deploy, first deploy after a release adds a question, or
`--setup`; `--notifications on|off`, `--push-url <https url>|none` for scripts) asks whether to turn
notifications on (default off; never-asked servers stay off without a terminal) and for the owner's own
push gateway URL, and keeps the answers in the server's `.env` as `RAINDROP_NOTIFICATIONS_ENABLED` and
`RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL`. Before replacing the running server it runs
`docker compose run --rm --no-deps -T server check` on the new image and stops if that fails. Phone
pushes on the same host are `./push-setup.sh` (the gateway's credentials into `data/push`; it no longer
touches `.env`, the server setup owns the URL), after which `deploy.sh` also starts the `pushgateway`
service — see
[`docs/push-gateway.md`](docs/push-gateway.md#beside-the-server-on-the-owners-own-docker-host).

## Warnings are errors; no release with either

**A release cannot be published while any platform has a compilation error, and every warning is an
error.** `Directory.Build.props` sets `TreatWarningsAsErrors` (and `MSBuildTreatWarningsAsErrors`) for
every project, so a compiler, nullable, analyser or NuGet-audit warning (a dependency with a known
vulnerability) fails `dotnet build` locally, in `ci.yml`, and in each OS's `dotnet publish` in
`release.yml` (Linux, macOS, Windows) — and nothing is published unless all of those succeed. When you
see a warning, fix it in the same change; never add `NoWarn`, `#pragma warning disable` or
`TreatWarningsAsErrors=false` to get a build through. A vulnerable transitive package is fixed by
referencing a patched version directly. A new project inherits the props file automatically; keep it
that way. See [`docs/ci-and-releases.md`](docs/ci-and-releases.md).

## Architecture

A solution of eleven projects targeting `net10.0` (`RaindropServer.Tests` and `PushGateway.Tests` are the
xUnit suites), built against the sibling RaindropProto checkout:

- **RaindropServer** (`RaindropServer/`) — the library: hosts an ASP.NET Core app on a background
  thread and owns the domain layer (users, sessions, the member roster and presence,
  roles and permissions, channels and their messages, push events, the database abstraction). **It
  knows no transport** — no gRPC or protobuf package — and maps no route of its own except the voice
  signalling relay's (`VoiceSignalRoutes`).
- **RaindropServer.Grpc** (`RaindropServer.Grpc/`) — the transport: compiles
  `../RaindropProto/raindrop/v1/*.proto` (`Grpc.Tools`, C# into `obj/`, never committed), implements every
  `raindrop.v1` service as a thin layer over the library (`Services/`, `Mapping/`), and holds
  `RaindropInterceptor` (sessions, error statuses) and the event stream (`Events/`).
- **RaindropServer.Data.Sqlite / .Postgres / .SqlServer** — the database modules. Each is a separate
  assembly holding one `IDatabaseDriver` and the client library for that database.
- **RaindropServer.Voice.LiveKit** — the media module: carries voice calls on a LiveKit sidecar
  (tokens, the room API, the signalling relay) behind `IVoiceTransport`. No LiveKit SDK — the JWTs are
  hand-written, and the room API is binary Twirp over LiveKit's RoomService messages, vendored in
  `Protos/` from the protocol version the pinned `livekit-server` image is built against. Idle unless
  `voice.provider` names it.
- **RaindropServer.Dashboard** — the owner's web dashboard ([`docs/dashboard.md`](docs/dashboard.md)):
  server status, process and machine resource use (only the container's own when it runs in Docker),
  connected clients, accounts, and account recovery (the console's `reclaim`, from a browser). It
  listens on **a port of its own** — a `ServerListener` in `ServerHostOptions.Listeners`, whose
  connections from addresses outside `dashboard.allowedNetworks` are dropped before TLS, and whose
  endpoints carry `ListenerScope("dashboard")` so they answer only there while gRPC answers everywhere
  else. Its own username and password (not a Raindrop account), created on first visit with a one-time
  setup code printed at start; in-memory cookie sessions. The page is plain HTML/JS embedded in the
  assembly, under a strict CSP. Host metrics are per OS (`/proc`, Mach/`sysctl` and Win32 P/Invoke),
  container metrics read the cgroup. It also manages roles (`DashboardRoles`: list, edit permissions,
  create, delete, give and take away) and kicks, bans and invites (`DashboardModeration`), each change
  written to its audit log. A second page, Reports (`#reports`,
  `DashboardReports`), lists, resolves, dismisses and reopens reported messages, deletes the message and kicks or
  bans its author; `GET /api/status` carries `openReports`. Idle unless `dashboard.enabled`.
- **PushGateway** (`PushGateway/`) — a small, stateless ASP.NET Core service that a **server owner**
  runs, unless they use one run by somebody they trust ([`docs/push-gateway.md`](docs/push-gateway.md)). It holds the APNs `.p8`
  key and the Firebase service account of the app the members install, and can push only to that app. A phone registers its
  platform token with it (`POST /v1/register`) and gets back a sealed gateway token, which servers
  cannot read or forge; servers then send it AES-GCM-encrypted pushes (`POST /v1/push`), which it
  forwards to APNs or FCM as opaque data without ever learning their contents. It stores nothing,
  logs no token or payload, and rate limits per address and per device. It does not reference the
  library. `PushGateway.Tests` hosts it in memory with fake APNs and FCM handlers.
- **ServerCli** (`ServerCli/`) — the executable everyone runs. It reads `raindrop.json`, enables one
  database module, registers the domain (`AddRaindropServer`) and the gRPC transport
  (`AddRaindropGrpc`), starts the server, and hosts the owner's console. `ServerCli probe <url>` asks a
  running server for its handshake instead.

Raindrop is decentralised: every server is independent, and a client holds a **separate GUID per
server**. Nothing in here may assume another server exists.

Every server starts out identical because every owner runs this same CLI — what makes one server
different from another is its address and its users, and implicitly its database and its plugins.
The protocol every server speaks lives outside this repo, in RaindropProto, shared with the client so
the two cannot disagree about a field. Rules belong in the library; `RaindropServer.Grpc` only
translates between that protocol and the library's own records.

### gRPC services

Full reference: [`docs/grpc-services.md`](docs/grpc-services.md). Every client call is gRPC (HTTP/2,
TLS), package `raindrop.v1`, one service per domain: `ServerService`, `UserService`, `MemberService`,
`RoleService`, `ChannelService`, `TextChannelService`, `VoiceService`, `DeviceService`,
`DeliveryService`, `AttachmentService`, `NotificationService`, `EventService`. Each lives in
`RaindropServer.Grpc/Services/` and does three things: read the request (ids through `Wire.Id`), call
the library service that owns the rule, map the record it returns (`Mapping/ToWire`). The library's
contract records are not protobuf types and must stay that way.

- **Authentication**: `RaindropInterceptor` resolves `authorization: Bearer <token>` metadata through
  `ISessionStore.TryValidate` before any handler runs (`missing_token`, `invalid_session`) — for every
  call shape, streams included. Right after, it takes one token from the account's bucket for the
  method's policy class (`AccountRateLimiter.Acquire`, `RateLimitPolicies.For`; see **Configuration**). A method marked `[AllowAnonymous]` skips it; ten do (`GetServerInfo`,
  `GetUserStatus`, `CheckUsername`, `BeginAuth`/`CompleteAuth`/`RequestRecovery`, and `GetSealedRoot`/`GetRecoveryAuthority`/`StartPairing`/`TakePairingApproval`). Handlers read the caller with `context.Session()`.
- **Errors**: services and the library throw `ApiException` (`ApiException.Conflict("username_taken",
  …)`). Its `ApiErrorKind` picks the gRPC status (BadRequest→INVALID_ARGUMENT, Unauthorized→
  UNAUTHENTICATED, Forbidden→PERMISSION_DENIED, NotFound→NOT_FOUND, Conflict→FAILED_PRECONDITION,
  TooLarge→RESOURCE_EXHAUSTED, Unavailable→UNAVAILABLE), and its code becomes the
  `google.rpc.ErrorInfo.reason` (domain `raindrop`) in the details trailer — what clients branch on.
  An `ApiException` may also carry `Metadata` (sent as `ErrorInfo.metadata`) and `RetryAfter` (sent as a
  `google.rpc.RetryInfo` detail next to the `ErrorInfo`); rate-limit refusals set it, except the cooldown in `ResetGroup`.
  Anything else is `INTERNAL`/`internal_error`, logged, never leaked. Every reason is listed in
  `../RaindropProto/docs/errors.md`; a new one goes there too.
- **Ids** arrive as strings: malformed is `invalid_payload`; empty becomes `Guid.Empty`, which the
  domain refuses with its own code exactly as it did a missing id.
- **Absent vs empty**: proto3 cannot send null, so where absent means something different the protocol
  uses `optional` or a wrapper (`PermissionSet`, `ExtensionList`, `AttestedFiles`) and the service maps
  it back to null. Keep it that way when adding fields.
- **Routes**: `ServerHost` maps every `IRouteContributor`; `AddRaindropGrpc` registers the one mapping
  the services. Messages are capped at 1 MiB (`MaximumMessageBytes`); attachment frames are 256 KiB.
- **The one route clients use that is not gRPC** is `/api/channels/voice/signal/{path}`: LiveKit's own
  signalling WebSocket, relayed. It is why Kestrel still speaks HTTP/1.1 beside HTTP/2. The owner
  dashboard's JSON routes are on their own port and answer nowhere else.

Adding an RPC: add it to the `.proto` in RaindropProto (its CLAUDE.md has the rules — own
`<Rpc>Request`/`<Rpc>Response`, never renumber), override it in the matching `*GrpcService`, map with
`Wire`/`ToWire`, add a `GrpcTests` case if it is a new shape, and update both docs folders.

### Wire format

Protobuf only — see [`docs/wire-formats.md`](docs/wire-formats.md) and RaindropProto's
`docs/conventions.md`. UUIDs are canonical lower-case strings (certificates and attestations sign ids as
text), times are `Timestamp`, crypto blobs are `bytes`, open sets (permissions, channel types, leave
reasons, capabilities) stay strings and closed ones (presence, user state, role kind, attachment kind,
upload state, removal kind, screen share kind, report status, identity reset reason, push platform) are enums with an `UNSPECIFIED` zero. The only non-protobuf bytes the server handles are
LiveKit's: its signalling (relayed as it came, except that loopback ICE candidates are pointed at the
address the client reached Raindrop by — `LiveKitCandidateRewriter`), Twirp's JSON error bodies, and its
JWTs.

### Transport security

Everything is TLS, always. `ServerHost` configures Kestrel with the certificate and enables HTTP/2 (gRPC)
and HTTP/1.1 (the voice relay's WebSocket), negotiated by ALPN. There is no plain-HTTP mode:
`tls.enabled: false` and `http://` URLs are startup errors, because clients pin this server's own
certificate and speak gRPC to it — a reverse proxy in front must pass TLS through.

Raindrop servers are self-hosted on whatever address their owner has, and most will never have a
CA-issued certificate, so `ServerCertificate` generates a self-signed one on first start and saves
it. That encrypts the connection but proves nothing about who is on the other end, so **clients are
expected to pin the fingerprint**: a client already stores a per-server GUID, and stores the
server's SHA-256 fingerprint alongside it the first time it connects, refusing to continue if it
ever changes. Same trust-on-first-use model as SSH. Point `certificatePath` at a CA-issued PFX
instead and clients can verify it normally.

The fingerprint is printed at startup, available from the `fingerprint` console command, and served
by `ServerService.GetServerInfo`.

TLS is 1.3-only (`tls.allowTls12` to relax; macOS cannot serve 1.3, so it allows 1.2 there too), and a
generated certificate is ECDSA P-256. A long-lived **server identity key** (`ServerIdentityKey`,
`server-identity.key`) signs the certificate's fingerprint; `GetServerInfo` serves the key and
signature, and clients pin the key so a replaced certificate is followed only when that key vouches
for it. See `docs/transport-security.md`. LiveKit's API URL must be https unless loopback or a
container name, and weak or `--dev` LiveKit secrets are refused (`LiveKitOptions.Validate`, which also
refuses a quoted, placeholder or barely-varied secret, and LiveKit's `ws://` client address pasted
into `apiUrl`).

Two consequences worth remembering:

- The identity key file **must persist** (and the certificate should). Losing the key locks out every
  client that pinned it. In Docker both live on a mounted volume for exactly this reason.
- Nothing sensitive goes in a URL or a header: ids and usernames travel inside protobuf
  request bodies; metadata carries only the session token.

This is transport encryption: the server can read everything it stores and relays. End-to-end
encryption sits on top — see **End-to-end encryption** below.

### End-to-end encryption

`RaindropServer/E2ee/`; full reference [`docs/e2ee.md`](docs/e2ee.md). MLS runs on clients (the Rust
core in `../RaindropCrypto`); **the server holds public keys and opaque blobs only**. Implemented so far:
the identity layer, the MLS delivery service, encrypted text messages, attachments and encrypted calls.

- **Identity key per user** (Ed25519, public half stored in `raindrop_user_identities`); the first
  device signed in establishes it, later certificates signed by another key get `identity_mismatch`.
- **Devices** (`raindrop_devices`) are registered from a certificate (`E2ee/DeviceCertificate.cs`,
  parsed from the exact bytes the Rust core writes — the signature covers the ids *as text*, so they
  are never re-formatted) and revoked, never deleted.
- **Session binding**: there are no passwords; a device key opens a session already bound to it
  (`CompleteAuth`, `UserSession.DeviceId`; `DeviceService.BindSessionAsync` is the older route for an
  unbound session). Revoking another device, approving a pairing and leaving the server need a bound
  session. `RegisterDevice` needs one too and only re-confirms the session's own device
  (`certificate_mismatch` for any other certificate), so a new device always goes through `CompleteAuth`,
  where the authenticator is asked for. Revoking a device ends its sessions.
- **Recovery wait** (`raindrop_pending_recoveries`, `UserService.RequestRecovery`): a device that proves
  it holds the identity key but has no authenticator code is let in after `E2eeOptions.RecoveryWait`
  (`users.recoveryWaitDays`, 7 by default, 0 = never); `e2ee.recovery.changed` tells the account and any
  bound session cancels it for good (`DeviceService.CancelRecovery`). See `docs/e2ee.md`.
- **Reclaiming an account** (`AccountClaimService`, console `reclaim <user>`): a one-time claim code,
  redeemed in `CompleteAuth` (`claim_code`), resets the old identity visibly and hands the account to
  a new one. See `docs/e2ee.md#reclaiming-an-account`.
- **Replacing an identity** (capability `identity.replacement.v1`, `ServerIdentity.IdentityReplacementCapability`):
  for a device stolen while unlocked. `CompleteAuth` with `identity_replacement` (`DeviceAuthService.ReplaceIdentityAsync`)
  puts a new identity in the old one's place when the account's **recovery authority**
  (`raindrop_recovery_authorities`, set by `PutRecoveryAuthority`, once; changed by `AccountSecurityService.RotateRecoveryAuthorityAsync`; `E2ee/IdentityReplacement.cs`) signed
  it, plus an authenticator code when the account has one or had one in the last 30 days
  (`raindrop_displaced_authenticators`, the oldest five kept, valid for a replacement only; wrong codes
  are counted apart from adding a device). One transaction (`IIdentityReplacementStore.TrySwapAsync`,
  migration 0011); `AccountGate` serialises sign-in, the swap and every write that guards the account.
  `RotateRecoveryAuthority` (new words) needs the same proof (the current words' signature over
  `RecoveryAuthority.RotationBytes`, then the code, same 30-day rule and lockout) and swaps the authority with
  `TrySwapAsync`'s sibling `TryRotateAuthorityAsync`; `invalid_rotation` is its refusal.
  Errors `invalid_replacement`, `invalid_rotation`, `authority_exists`, `invalid_authority`, `authority_not_found`.
  See `docs/e2ee.md#replacing-the-identity`.
- **Gone:** the per-server key backup (`IKeyBackupStore`; `raindrop_key_backups` stays, empty), device
  linking (`IDeviceLinkRelay`; pairing replaced it) and `ResetIdentity`. A claim code still resets an
  identity, and publishes `e2ee.identity.reset` (with its `reason`: `claimed`, or `recovery_words` for a replacement).
- **Erased accounts keep their identity key.** `ErasedMemberCleanup`, an `IErasureListener`, revokes the
  devices and drops the vault, authenticator and waits but keeps the public key, the recovery authority
  and the displaced authenticators (`IDeviceListener.OnErasedAsync`; a claim still drops all), and `CompleteAuth`
  refuses (`invalid_credentials`) another identity's certificate for an erased id before writing
  anything, so nobody can take over an id along with its authorship.
- **Delivery service** (`MlsDeliveryService`): one MLS group per channel at a time, named by its
  **generation** (group id = channel UUID, 16 big-endian bytes, for generation 0; those plus the
  generation as 8 big-endian bytes after a reset). A group nobody can process is replaced by
  `ResetGroup` (a member reports the commit or group info; a channel manager — `delete_channels` —
  needs no report), once per generation, announced by `e2ee.group.reset` under the
  `e2ee.group-reset.v1` capability; commits are attributed to the submitting device
  (`raindrop_mls_commit_devices`), and managers can ban a device or account from a group
  (`raindrop_mls_group_bans`, resets listed from `raindrop_mls_group_resets`). Commit bytes are
  relayed unchanged, since clients hash them; the server reads only the cleartext envelope (`MlsFraming`). **One commit per
  epoch** — epoch bump and log insert in one transaction, and `raindrop_mls_commits`' key
  `(channel_id, epoch)` refuses a second; the loser gets `epoch_conflict`. Every call needs a bound
  session. Who belongs is `IE2eeMembershipPolicy` (default: `view_channel`, plus `connect` for voice),
  checked on every request, fan-out, claim and Welcome, so lost access cuts traffic at once;
  `GroupMembershipReconciler` sends `e2ee.group.reconcile` on role/member/device changes and members
  commit the difference against `groups/roster` — the server cannot change a group. Key packages
  (one-time + last resort), Welcomes addressed to recipient devices the committer names, a bounded
  commit log (`resyncRequired` beyond it). Key packages must be `MLSMessage`-wrapped.
- **Encrypted messages** (`TextChannelService.SendEncryptedAsync`, `SendEncryptedMessage`): an MLS
  application message for the channel's group, epoch within `MaximumPastEpochs` of the group's
  (`stale_epoch` otherwise), from a bound session; stored as ciphertext in
  `raindrop_encrypted_messages` (a new table — `RelationalTextMessageStore` routes by
  `TextMessageRecord.IsEncrypted` and merges both tables for history under the same cursor), never
  archived. Plaintext `SendMessage` answers `encryption_required` unless `channels.allowPlaintextMessages`;
  the console's `purge-plaintext` deletes old plaintext and the deleted-message archive.
- **Message updates** (`Channels/Text/MessageUpdates.cs`, `EncryptedMessageGate.cs`, full reference
  [`docs/messages.md`](docs/messages.md#edits-reactions-and-replies)): an edit or a reaction is an
  encrypted MLS application message stored apart in `raindrop_message_updates` (migration 0004), so it takes
  no history slot, push, unread dot or read-marker move. The server cannot tell the two apart. Needs
  `SendMessages`, a bound session and `messages.updates.v1`; at most 30 per member and 100 from others per
  message, 256 KiB each side; the `messages` rate-limit class. Deleting a message or channel removes its
  updates (`MessageUpdateDeletionListener`). `ReportMessage` takes an `update_id` to report an edit.
  History pages are also cut at a 384 KiB budget (`MessagePage`), because gRPC refuses over 1 MiB.
- **Typing** (`Channels/Text/TypingService.cs`, [`docs/messages.md`](docs/messages.md#typing)):
  `TextChannelService.NotifyTyping` publishes a `typing` event to the others who can see the channel; needs
  `SendMessages` and `typing.v1` (`TypingCapability`, always advertised). Nothing stored; at most one per
  member per second is passed on, the rest ignored. Mentions are client-side: the payload carries them, the
  server never learns who is mentioned.
- **Pinned messages** (`Channels/Text/MessagePins.cs`, [`docs/messages.md`](docs/messages.md#pinned-messages)):
  `PinMessage`, `UnpinMessage` and `ListPins`, capability `messages.pins.v1` (`PinsCapability`, always
  advertised). Pinning needs `ManageMessages`; at most 50 per channel (`too_many_pins`). The server sees
  which message is pinned, never what it says. Stored in `raindrop_message_pins` (migration 0005); deleting a
  message or channel removes pins (`MessagePinDeletionListener`), as does `purge-plaintext`. Every change
  sends `pins.updated` with all of the channel's pins. Pin and unpin use the `messages` rate-limit class.
- **Disappearing messages** (`Channels/Text/DisappearingMessages.cs`, [`docs/messages.md`](docs/messages.md#disappearing-messages)):
  `SetDisappearingMessages` (`DisappearingMessageService.SetAsync`), capability `messages.disappearing.v1`
  (`DisappearingMessagesCapability`, always advertised). A text or direct channel keeps `disappear_after_seconds`
  (86400, 604800 or 2419200; 0 clears; `invalid_disappearing_time`); needs `ManageMessages`, or being a member of
  a direct channel. It applies to messages sent afterwards: `SendEncryptedAsync` stamps each with `expires_at`, and
  its updates copy it. Plaintext is refused while the timer is on (`encryption_required`), because deleted
  plaintext is archived. `DisappearingMessageSweeper` (hosted, every 30 s, batches of 200) runs every
  `IMessageDeletionListener` (updates, pins, files) and then removes the rows, tombstones too, with no event;
  clients go by their own clock. Reports about a message are kept. Migration 0009; `changes` rate-limit class.
- **Attachments** (`RaindropServer/Attachments/`, full reference [`docs/attachments.md`](docs/attachments.md)):
  files are encrypted by the sender under a per-file key (the Rust core's chunked `raindrop/attachment/v1`
  format), streamed up as ciphertext (`Upload`, a client stream of 256 KiB frames the service writes in
  8 MiB chunks), and named by id in `SendEncryptedMessage`'s `attachment_ids`; the key
  travels inside the MLS message. The server sees only a file's channel, declared extension and size — the
  ciphertext length fixes the plaintext length exactly (`AttachmentFormat`), which is how
  `attachments.maximumFileSizeMegabytes` is enforced without trusting the client.
- **Reports** (`MessageReportService`): a device attests every message it sends (Ed25519 over the
  channel, client message id, time, type and body, inside the encrypted payload); a reporter reveals
  the text and the attestation, the server verifies it against the sending device's key (or the key in
  the presented `SenderCertificate`, if the same identity key certified it for that author and device) and stores
  it (a NUL as U+FFFD; at most `MaximumEncryptedMessageBytes` of UTF-8) in `raindrop_message_reports` — the only encrypted-message text the server ever holds — and
  sends `message.reported` to administrators (`administrator`, checked server-wide whatever the channel). Review (capability `moderation.reports.v1`, `ServerIdentity.ReportsCapability`): a report has a
  `ReportStatus` (stored as `open`/`resolved`/`dismissed`), `ListAsync` pages by `MessageCursor` over
  `(reported_at, report_id)` — server-wide with no channel, else per channel — and `ResolveAsync` closes or
  reopens it, sending `message.report_updated` (nothing if neither the status nor the note changes); report times are cut to
  the microsecond with `MessageClock.Now`. `ListAsync`, `FindAsync`, `SetStatusAsync` and `CountAsync(ReportStatus)` of `IMessageReportStore` have
  refusing defaults. `ListReports` and `ResolveReport` need `Administrator` (the owner included), not
  `ManageMessages`; `ListReports` with a channel also needs the caller to see it, and `ResolveReport` checks
  the permission first. `ListFromConsoleAsync` lists with no check (the dashboard). Console: `reports [all]`, `report-resolve`, `report-dismiss`
  (`ResolveFromConsoleAsync`: no permission check, `resolved_by` null). `TextChannelService.DeleteFromConsoleAsync`
  deletes any message but a direct channel's for the owner (same listeners and `message.deleted`;
  `MessageDeletion.DeletedBy` is `Guid.Empty`, `deleted_by` null). Migration 0010; `ResolveReport` is in
  the `changes` rate-limit class. A message with
  files is attested under `raindrop/message-attestation/v2`, which also signs each file's id and ciphertext
  hash. The report gets the files the server stored with the message, but only if the attestation names at
  least one of them (or the report is of an edit); names that match nothing are ignored, not refused.
  **Files** (capability `moderation.report_files.v1`, `ServerIdentity.ReportFilesCapability`): a reporter may
  reveal the files' keys (`RevealedFiles`; an unknown id is ignored, a key that is not 32 bytes is
  `invalid_attachment`), and the body may then be empty. `raindrop_report_files` (migration 0012) copies what
  the server stored. `Download` with `report_id` goes through `MessageReportService.RequireFileAsync`
  (`administrator`, no channel check) and `AttachmentService.OpenForReportAsync`. While a key is held,
  `IAttachmentStore.ListDeletedAsync` skips the file; `ReportFileKeySweeper` (hourly) erases keys of reports
  closed more than `MessageReportService.FileRetention` (7 days) ago. The server never decrypts a file, but
  whoever runs it could while the key is there. The dashboard lists the files and cannot open them.
- Ed25519 verification is BouncyCastle, confined to `Security/Ed25519Signatures.cs` (.NET has none).
- Seams: `IDeviceStore` (a driver factory with a refusing default), `IPairingRelay`,
  `IDeviceListener`, `ISessionStore.BindDevice`/`RemoveAllForDevice` (refusing defaults), `E2eeOptions`;
  `IE2eeMembershipPolicy`, `IMlsGroupStore`/`IKeyPackageStore`/`IWelcomeStore`; registered by
  `AddRaindropE2ee`, called from `AddRaindropServer`. Capabilities `e2ee.devices.v1`, `e2ee.delivery.v1`, `e2ee.group-reset.v1`, `identity.replacement.v1`;
  `attachments.v1` while attachments are enabled.

### Users

`RaindropServer/Users/` holds the domain; `UserGrpcService` its wire surface.
`UserService` owns every rule, so the service stays thin and drivers stay dumb. The domain's contracts
live in the library next to `UserService` — it returns them, and the gRPC layer maps them.

The lifecycle (`UserStatus`) is the thing to keep straight:

- **First sign-in is registration.** A client arrives with only its GUID and a device key, claims an
  unused username, and gets a session back in the same call (`CompleteAuth`). There are no passwords.
- **Usernames are unique per server**, compared on a lower-cased `username_normalized` column with a
  unique index. The same person can be `alice` here and `alice42` elsewhere.
- **Sessions live in memory only** (`InMemorySessionStore`) and are deliberately never persisted, so
  a restart logs everyone out. Clients log out when they close; a 12-hour idle timeout is the backstop
  (an open event stream renews its session, and its heartbeat timeout ends it when the client is gone).
- **Leaving preserves or erases.** `LeftDataPreserved` keeps the username (still reserved) until
  `data_expires_at`, capped at two years by `UserOptions.MaximumDataRetention`;
  `RetentionCleanupService` sweeps expired ones on a timer and at startup. `Erased` nulls the
  username immediately. Leaving needs a device-bound session. Once an account is erased (by
  `UserService.LeaveAsync` or the sweep) every `IErasureListener` (`Users/`, `TryAddEnumerable`) is called;
  `ErasedMemberCleanup` is the E2EE one, and `ErasedMemberProfileCleanup` deletes the profile.
- **A moderator can remove a member** (`Removed`, state name `removed`; see **Members**). The account keeps
  its username and data, with no expiry sweep, and the member comes back when the removal is over. Before
  an account is created or brought back, `UserService` asks an `IAdmissionPolicy`
  (`AdmissionRequest(UserId, Kind NewAccount|Returning, InviteCode)`) from
  `RegisterForDeviceAsync`, `RejoinForDeviceAsync` and `CheckReturningAsync` (which `DeviceAuthService.CompleteAsync` calls for a removed account before adding
  anything, so a removed member cannot even register a new device). The default is `ModerationAdmission`.
- **The UUID row always survives.** Messages are linked to the UUID, so an erased account leaves a
  tombstone row rather than a deleted one — and that UUID may register again from scratch, but only
  with the identity key it had (see **End-to-end encryption**). When it does, `Roles/ErasedAccountRoles`,
  an `IAdmissionPolicy` registered ahead of `ModerationAdmission`, first clears the roles the erased
  account left (`RoleService.ClearForNewAccountAsync`), and refuses with `last_owner` if it was the sole
  owner.

Raindrop accounts have no passwords; `raindrop_users.password_hash` is always NULL (migration 3 cleared
it; the column stays). `IPasswordHasher`/`Pbkdf2PasswordHasher` (PBKDF2-HMAC-SHA256, 210,000 iterations,
per-password salt, `pbkdf2-sha256$<iterations>$<salt>$<hash>`) remain only for the owner dashboard's own
sign-in. The per-address limit for calls with no session counts an IPv6 caller by its /64 and an
IPv4-mapped address as IPv4 (`Security/CallerAddress`, also used by the dashboard).

### Members

`RaindropServer/Members/` is the roster: who is on this server, and whether each of them is around
right now. There is no membership table — **a member is an active user** — because a Raindrop server
is one place rather than a directory of many, so `MemberService` reads the user store and asks an
`IPresenceTracker` for the half that is not persisted. `MemberService.ListMembers` is its roster surface; profiles are below.

**Presence is derived, never stored.** `PresenceStatus` is `Online` or `Offline`, and
`StreamPresenceTracker` — the default `IPresenceTracker` — answers it from the event stream registry: a
member is online exactly while they have a *visible* event stream open (`IEventConnectionRegistry.VisibleUserIds()`;
a stream opened hidden, for notifications, does not count — see **Events**). The stream ends when its session does,
and when its heartbeats stop for `EventOptions.HeartbeatTimeout` (60 s), so a client that was killed
rather than closed reads as offline about a minute later. Everybody is offline after a restart until
their clients reconnect. `PresenceBroadcaster` (an `IEventStreamListener` and `ISessionListener`)
publishes `member.presence` when a member's first visible stream opens or last one closes or is hidden.
The owner dashboard still counts every connection.

The enum is deliberately open-ended, and the thing that makes adding to it cheap is that nothing
persists its numbers. It is **declared in the order a roster shows them** and sorted on that
declaration order, so `Idle` or `DoNotDisturb` is added by inserting a value between `Online` and
`Offline` — no renumbering, no migration, and no separate ranking table to keep in step. What the
wire carries is the protobuf enum `raindrop.v1.Presence` (next free number for a new status), so
clients sort by their own copy of that order and a client too old to know a status reads
`PRESENCE_UNSPECIFIED`, which it shows as offline.

`IEventConnectionRegistry.VisibleUserIds()` answers for the whole roster at once, so a roster costs
one call however many members it has.

The roster is unpaged, and `IUserStore.ListByStatusAsync` is what it reads. A list sorted by presence
cannot be paged by the database anyway, since presence is not a column — a server large enough to
need paging needs presence to live somewhere queryable first.

#### Removing members, bans and invites

`Members/ModerationService` is the server-level kick and ban, plus invites; `MemberGrpcService` is its wire
surface (`RemoveMember`, `UnbanMember`, `ListBans`, `CreateInvite`, `ListInvites`, `RevokeInvite`).

- **`RemoveAsync`**: a kick needs `kick_members` and an `until` within `users.maximumKickDays` (30 by default);
  a ban needs `ban_members` and no `until`. Nobody removes themselves, anyone holding the owner role, or
  anyone whose role permissions are not a subset of the caller's — VoiceService's admin-mute rule and
  RoleService's "nobody hands out what they do not hold", generalised (`cannot_remove_member`). It writes
  the ban row (one per account; removing again replaces it) and, **only if the target was Active**, sets
  `UserStatus.Removed`, closes their event streams with `EventCloseReason.Removed`
  (`removed_from_server`), ends their sessions, tells session listeners and publishes `member.left` with
  reason `kicked` or `banned`. `RolePermissionResolver` grants a non-active member nothing, the roster
  leaves them out, and `member.left` makes `GroupMembershipReconciler` have members commit them out of every
  channel's MLS group, so no per-channel `BanFromGroup` is needed. Devices are kept, so an unban needs no
  re-pairing. A member who already left (preserved or erased) can still be banned: their state is unchanged,
  the ban row alone keeps them out, and preserved data still expires on time.
- **`UnbanAsync`** needs the permission for that kind; `ListBansAsync` needs `kick_members` or `ban_members`
  and lists only removals in force; `CreateInviteAsync`, `ListInvitesAsync` and `RevokeInviteAsync` need
  `create_invites`. The `*FromConsoleAsync` twins (console and dashboard) skip permission checks but keep
  the other rules.
- **Admission** (`ModerationAdmission`, the default `IAdmissionPolicy`): a ban or kick in force for the UUID
  is `banned`, checked by UUID whatever the account's state, so an erased account cannot re-register around
  a ban; an expired kick is deleted lazily and the member comes back normally. On `users.registration`
  `invite`, a `NewAccount` needs a valid invite (`invite_required` / `invite_invalid`); an invite presented
  on an open server is still spent, so who joined with which stays whole. Members who left on their own, and
  removed members whose removal is over, return without a code. Known limit: someone banned can make a
  new identity; on an invite-only server that needs a new invite, which is the real defence.
- **Invite codes** (`InviteCodes`): 16 characters of Crockford base32 in groups of four (`7K3M-QX2R-9TBD-W4HN`,
  80 bits), stored only as the SHA-256 hex of the normalised code (case, spaces and dashes ignored; `O` read
  as `0`, `I`/`L` as `1`). The code is returned once, by creation. Using one is a single
  `UPDATE … uses = uses + 1 WHERE usable`, so two people racing for the last use cannot both win;
  `raindrop_invite_uses` records who joined with which.
- Stores: `IServerBanStore` and `IInviteStore` (`RelationalServerBanStore`, `RelationalInviteStore`), created by
  `IDatabaseDriver` factories whose defaults refuse; tables are created by migrations 1 and 2 (see **Database
  modules**). `AddRaindropDatabase` registers the stores, `AddRaindropMembers` the service and the policy.

#### Profiles

A member can keep a profile on the server: a picture and an "about" line. **The server cannot read it.** The
client seals it under a profile key derived from the person's root secret and the server's identity key (see
RaindropCrypto's `docs/root-identity.md`), and other members learn the key from the person's encrypted messages.
The server stores a blob and sees that it exists, its size and when it changed. Capability `members.profiles.v1`
(`ServerIdentity.ProfilesCapability`, always advertised by `ServerCli`). Full reference:
[`docs/members.md`](docs/members.md#profiles).

- `Members/MemberProfiles.cs`: `MemberProfileRecord`, `MemberProfileEvent`, `IMemberProfileStore` (`Put`, `Delete`,
  `Find`, `ListUpdated`) and `MemberProfileService`. `SetAsync` needs an active member, refuses more than 64 KiB
  (`profile_too_large`), treats an empty blob as removal, cuts the time to the millisecond and publishes
  `member.profile` to everyone. `GetAsync` takes at most 12 ids (`too_many_profiles`) and returns only active
  members' profiles. `MemberService.ListAsync` fills `Member.ProfileUpdatedAt`.
- `ErasedMemberProfileCleanup`, an `IErasureListener`, deletes the profile when the account is erased, on leaving
  or by the retention sweep. A member who left keeping their data keeps it until then, and it is not returned while
  they are away.
- Stored in `raindrop_member_profiles` (migration 0008) by `RelationalMemberProfileStore`, created by
  `IDatabaseDriver.CreateMemberProfileStore` (the default refuses). `AddRaindropDatabase` registers the store and
  `AddRaindropMembers` the service. `SetProfile` uses the `changes` rate-limit class.

One naming trap worth knowing: a member's `presence` is not their `state`. `state` (`active`,
`left_preserved`, `erased`, `removed`) is the membership lifecycle from `Users/`; `presence` is whether they are
around — listening on a visible event stream. Members who have left, or were removed, do not appear in the roster at all.

### Roles and permissions

`RaindropServer/Roles/` decides what anybody is allowed to do; `RoleGrpcService` is its wire surface. **A role is a named set of permissions, a member holds any number of them, and what
they may do is the union.** Roles live on the server and are keyed to the member's UUID, matched at
login like everything else about them. A client is *told* what it may do, so it can grey out a
button rather than let a request fail — but it is never trusted about it: every check runs here.

`Permission` is a `[Flags]` enum backed by `long` rather than `int`, so the code has room for another
forty or so permissions; in the database they are stored **by name** (see **Database modules**). Permissions
are hard-coded per build: each server advertises the ones it knows through `ListPermissions` (with a
title and a category for an editor), so a client sees each server's own set. Users get roles only,
never permissions directly. The permissions are `ViewChannel`, `SendMessages`,
`AttachFiles` (add files to messages, checked in the channel beside `SendMessages`), `ManageMessages`, `CreateChannels`, `RenameChannels`, `DeleteChannels`, `ManageRoles`,
`Administrator`, for voice `Connect`, `Speak`, `Video`, `ScreenShare` and `MuteMembers` (the last checked server-wide,
never per channel — a mute for everyone follows its target into every call), and for removing people
`KickMembers` (`kick_members`) and `BanMembers` (`ban_members`), both Moderation, and `CreateInvites`
(`create_invites`, Administration). The three are not default member permissions, and `RoleOptions` lists
them with the other "dangerous" defaults it warns about.

Two conventions hold everywhere:

- **Permissions travel as names, never as a bitfield.** `view_channel`, `manage_roles`, and so on. A
  client too old to know a permission lists the ones it understands and ignores the rest, exactly as
  it does with `PresenceStatus` and `ChannelType`. `PermissionNames` is the single table everything
  is derived from — the wire names, the parser, and the catalogue `RoleService.ListPermissions`
  serves — so adding a permission means adding one row to it.
- **`Administrator` is expanded, never compared literally.** `PermissionExtensions.Expand` turns it
  into every permission this build has, so an administrator is never refused something merely
  because the bit for it was not set when their role was written. That is what keeps the owner role
  correct as the enum grows.

#### The two built-in roles

Seeded by `RoleService.EnsureBuiltInRolesAsync`, which `InitializeRaindropDatabaseAsync` calls
alongside the schema — before `ServerHost.Start`, deliberately not as a hosted service, because a
hosted service has no guaranteed ordering against Kestrel and the very first request to a fresh
server is somebody registering and expecting to own it.

- **`everyone`** — what an account can do here before anybody has granted it anything. Nobody is
  *assigned* it; holding it is what being an active member means, so the resolver folds it in for
  everyone and it is refused as a target for assign and unassign. Its permissions are editable (that
  is how an owner closes a server down to read-only); its name is not, and it cannot be deleted. It
  is seeded from `RoleOptions.DefaultMemberPermissions` — view, post, attach files, create channels,
  connect, speak, video, share screen — and *only* seeded: changing that setting later does not reach back and overwrite what
  administrators have since made it. A permission a later build introduces for everybody reaches an
  already-seeded `everyone` role **once**, through `PermissionRollouts` (recorded in
  `raindrop_permission_rollouts`, so an owner who removes it keeps it removed). The list is in code
  on purpose: the shipped `raindrop.json` names defaults explicitly, and an owner's older copy must
  not decide whether members ever get a new permission.
- **`owner`** — holds `Administrator`, and is neither editable nor deletable. A server whose
  administrative role could be stripped of its permissions is a server nobody can administer again.

**The first UUID to register is granted the owner role**, by `OwnerClaim`, an `IRegistrationListener`
that `UserService` calls after the account row is written. That interface exists so `Users/` never
learns what a role is; a listener that throws is reported and stepped over, because the account is
already written and refusing the session would lock the client out of a server it has just joined.
Ownership is claimed only while nobody holds it, so the second member to register is an ordinary one,
and it can be turned off with `RoleOptions.FirstMemberBecomesOwner` on a server whose owner is
granted the role from the console instead.

#### Who may change what

Every write goes through `RoleService`, which has one core method per operation taking the caller's
permissions (`Permission? caller`). The gRPC methods pass the caller's; the dashboard
uses the `*FromConsoleAsync` twins (`Create`, `Update`, `Delete`, `Assign`, `Unassign`) and
`GetForConsoleAsync`, and the console's `grant` and `revoke` use `GrantFromConsoleAsync` and
`RevokeFromConsoleAsync`. They skip the permission check — the owner at the console is trusted — but keep the built-in role rules,
unique names, the last-owner guard and the events. Two rules do the work:

- **The built-in roles are protected**, as above.
- **Nobody may hand out what they do not hold.** Creating, editing, deleting, assigning or
  unassigning a role is refused unless the caller already holds every permission involved — and for
  an edit, that means the set the role *already* grants as well as the set it is being given, or
  editing would be escalation by another route. So `ManageRoles` lets somebody delegate their own
  authority and no more; it is not a path to `Administrator`. Holding `Administrator` satisfies the
  rule trivially, which is the point of it.

One more guard: **the last member holding the owner role keeps it.** There is no account above them
to put a server with no owner right again. Ownership is transferred by granting the role to somebody
else first. The console's `revoke` checks this too: `RevokeFromConsoleAsync` answers with a line saying so
instead of throwing, and changes nothing.

#### Resolving

`RolePermissionResolver` is the only implementation of `IPermissionResolver`, and every permission
check in the server comes through its one method. It re-reads membership from the user store first —
a session outlives the account behind it, so a member who left in one session cannot keep acting
through a token still held in another. That check is also what makes it safe to keep role
assignments after somebody leaves: they grant nothing until the account is active again, and are
still there if they rejoin.

Roles are **server-wide**, and roles are the **only** source of permissions: creating a channel grants
its creator nothing (the old channel-creator rule, and `RoleOptions.ChannelCreatorModeratesOwnChannels`
with it, are gone; the `roles.channelCreatorModeratesOwnChannels` key still loads but only warns). The
`ChannelRecord?` parameter is kept as the place per-channel role overrides would go, if they are ever
wanted. The one exception is a **direct channel**, which the resolver answers for before any role,
`Administrator` and the owner role included: anybody but its two members gets `None`, and they get
`ViewChannel`, plus `SendMessages` and `AttachFiles` (if their roles grant them) only while
`ChannelOptions.AllowDirectMessages` is on, their roles allow posting and neither has blocked the other.
Nobody manages it. Authors deleting their own messages is ownership, not a permission, and is checked elsewhere.

Drawing a channel list asks the resolver once per channel, so the union of a member's roles is cached
in `RolePermissionCache` and every write through `RoleService` clears the whole thing. The
invalidation is blunt on purpose: role changes are rare, a stale permission is a security bug, and a
cold cache costs one query. It is correct because a Raindrop server is a single process — the same
assumption `InMemorySessionStore` makes. A role granted directly in SQL takes effect on the next
restart, which is why the console commands go through the running server's own `RoleService`.

### Channels

Channels are how members talk to each other. There are two kinds, and the split runs all the way
down the code:

- **Text channels** — messages in chronological order. Implemented.
- **Voice channels** — a group call with camera video and screen sharing. Implemented, with the
  audio on a LiveKit sidecar — see **Voice** below.

`RaindropServer/Channels/` holds what every channel has in common — the record, the name policy,
permissions, and `ChannelService` for the lifecycle (create, list, get, rename, delete).
`RaindropServer/Channels/Text/` holds everything that is only true of text channels, and
`RaindropServer/Channels/Voice/` everything only true of voice channels — added without touching
`ChannelService`. On the wire the split is `ChannelService`, `TextChannelService` and `VoiceService`.

What keeps the shared half from growing a `switch` over the type is `IChannelModule`: one small
registration per kind of channel, saying which type it implements and how to delete what a channel
of that type holds. `ChannelService` refuses to create a type no module claims — which is the single
line of defence that keeps a channel type from appearing before the code that runs it — and calls
the module when a channel is deleted, so the shared code never learns what a message is. The module is
handed the whole `ChannelDeletion` (channel record, who, when) rather than an id, so it can preserve what it
is about to destroy. A module depends on stores, never on its type's service: every module is a
dependency of `ChannelService`, which the type's service depends on in turn, so the reverse would be a
cycle (`ChannelAudience.For` is the static a module uses for its events' audience).

Channel names are unique per server, on a lower-cased `name_normalized` column with a unique index,
so `#general` means one place to everybody. Same rule, same reasoning, and nearly the same policy
class as usernames.

**Direct messages** (`Channels/DirectMessages.cs`, `DirectMessageService`, `IMemberBlockStore`; full reference
[`docs/channels.md`](docs/channels.md#direct-messages)): capability `channels.direct.v1`
(`ServerIdentity.DirectMessagesCapability`), advertised only while `channels.allowDirectMessages` is on.
`OpenDirect` makes, the first time, the one channel for a pair: a `ChannelRecord` with `DirectA` and `DirectB`
(`IsDirect`, `Participants`), a text channel inside, on the wire type `direct` with `participant_ids`. Its name is
reserved, `@dm:` and 32 hex characters of a SHA-256 over both ids, which `ChannelNamePolicy` can never produce.
Opening needs `SendMessages` and the switch on, and the target must be an active member (`member_not_found`).
`direct_messages_disabled` and `invalid_direct` (oneself) are the new errors. Who sees it is only
`RolePermissionResolver` (see **Resolving**), so every audience, the group roster, key-package claims and pushes
leave out everybody else, the owner too. `BlockMember`, `UnblockMember` and `ListBlocked` keep
`raindrop_member_blocks` (migration 0007); a block works both ways, is silent, and sends the pair
`channel.updated` so their composers follow. `ArrangeChannels` refuses a direct channel (`invalid_direct`), and a
report from one goes to administrators, as every report does. A push for one has `"direct": true`. The
three new calls use the `changes` rate-limit class. Turning the switch off keeps existing channels readable, but
closed to posting.

**Order, categories and topics** (`Channels/ChannelLayout.cs`, `ChannelLayoutService`; full reference
[`docs/channels.md`](docs/channels.md#order-categories-and-topics)): capability `channels.layout.v1`
(`ChannelLayoutCapability`, always advertised). `ListChannels` gives channels in no category first, then each
category's in the categories' order, each by position then name, plus every category; a new channel goes at
the end of those in no category. Topics are at most 1024 characters, control characters turned into spaces;
categories at most 50, names 1 to 64 characters; `ArrangeChannels` takes at most 500 placements of each
kind, positions 0 to 100000. `SetChannelTopic`, `ArrangeChannels` and the three category calls all need
`RenameChannels` server-wide (no new permission) and use the `changes` rate-limit class. Topics and category
names are readable by the server, like channel names. A topic change sends `channel.updated`; anything else
sends `channel.layout`, per recipient. `RelationalChannelStore.UpdateAsync` writes the name and topic only;
`IChannelLayoutStore` writes order and category.

#### Messages

A message belongs to a channel and is tied to the author's **UUID** — never to their account, which
may be erased, and never to their username, which may change. `UserService.LookupUser` is how a
client turns that UUID into a name to show.

**Deleting a message keeps the row.** The text is nulled and `deleted_at` / `deleted_by` are set, so
the message stays in place as a tombstone the client renders as "message deleted". The same shape as
an erased user: the tie between a message and a UUID is not something anyone can remove. It also
keeps history paging honest, because the row a client's cursor points at cannot vanish underneath it.
Deleting a *channel*, by contrast, does remove its messages — the module for the type does that just
before the channel row goes.

**But the text is copied first.** Nulling it would destroy it, so before it goes the original is written to
`raindrop_deleted_messages` (message id, channel id and name, author, content, sent/deleted times, who deleted
it, and an open-string `reason`: `message_deleted` or `channel_deleted`) — for a single message and for every
message in a deleted channel. It is **for the server owner, in the database, and nowhere else**: no endpoint,
permission or event exposes it and no client is sent it. It is not erasure — it outlives an erased author's
account, with no retention sweeper — so clients say "the server owner keeps a copy" when asking to confirm.
The copy is made by `ArchivingMessageDeletionListener`, the default `IMessageDeletionListener` (the plugin
seam: register more with `TryAddEnumerable`, they run beside it). Listeners run **before** the text is
destroyed and are **fail-closed**, unlike `IRegistrationListener`: one that throws stops the delete with
nothing changed and nothing published, so they must be idempotent (the archive's key is the message id and
its insert skips what is there). Full detail: [`docs/messages.md`](docs/messages.md).

Who may delete what — two independent rules:

- **Anyone may always delete their own message.** No permission is involved (not `ManageMessages`, not
  `SendMessages`); they only need to be able to see the channel.
- Deleting **someone else's** needs `ManageMessages` in that channel (the owner's dashboard uses
  `DeleteFromConsoleAsync`).

History is paged backwards, newest page first, through an opaque cursor. The cursor is a
`(sent_at, message_id)` pair rather than a timestamp alone, because two messages can share a
timestamp and the id breaks the tie — so a page boundary always falls between two specific rows and
paging can neither repeat nor skip a message. Each page arrives in chronological order, the way it is
rendered; `next_cursor` leads further into the past and is absent at the beginning of the channel.
`around_message_id` and `after` (capability `history.around.v1`) read a page centred on a message, or
forwards from a cursor, and a page then also carries `newer_cursor` (`TextChannelService.ReadAroundAsync`
over `ITextMessageStore.ReadHistoryAfterAsync`). Message times are cut to the microsecond when accepted
(`TextChannelService.UtcNow`), the finest every database keeps, so a time reads back exactly as its
event sent it — which markers and cursors depend on.

#### Permissions

Channels own no permission rules of their own: every check goes through the one `IPermissionResolver`
that `Roles/` registers — see **Roles and permissions** above. What channels contribute is which
permission each operation needs (`SendMessages` to post, `RenameChannels` to rename,
`DeleteChannels` to delete, `ManageMessages` to remove somebody else's message) and the fact that
`ChannelService.ResolveAsync` asks once and hands the answer to the type's own service.

Every channel a client is shown carries `your_permissions`, so it can grey out what the caller cannot
do instead of guessing at the server's rules. A channel the caller may not see is reported as
`channel_not_found` rather than forbidden, so the API cannot be used to enumerate channels somebody
has been kept out of.

### Voice

`RaindropServer/Channels/Voice/`; full reference [`docs/voice.md`](docs/voice.md). **Raindrop is the
authority, the media server only carries media.** `VoiceService` decides who may join (`connect`),
speak (`speak`, and no mute for everyone), show their camera (`video`, within the server's per-call
cap), share their screen (`screen_share`, within its own cap) and moderate (`mute_members`); the
transport is told the outcome as one `VoicePublishGrant` — a join token whose `canPublishSources`
names exactly the granted sources, `UpdateParticipant` when that changes mid-call.

- **Seams**: `IVoiceTransport` (LiveKit via `AddRaindropLiveKit`, registered *before*
  `AddRaindropServer`; otherwise `UnavailableVoiceTransport` refuses every join with
  `voice_unavailable`), `IVoiceSignalRelay`, `IVoiceStateStore` (in-memory — a call cannot outlive the
  sessions in it), `IVoiceMuteStore` (persisted, `raindrop_voice_mutes`), `IVoiceJoinPolicy` (plugins
  may refuse a join). Leave reasons and transport names are open strings.
- **No webhooks.** LiveKit's would have to call Raindrop's self-signed HTTPS. Join and leave are gRPC
  calls (the roster updates instantly; a joiner is *pending* until LiveKit reports them), and
  `VoiceMaintenanceService` — one loop, so work and reconciliation never race — reconciles every 5 s
  both ways: drops participants LiveKit has not seen for 20 s and sessions that ended, and **removes
  anybody in a Raindrop room Raindrop did not admit**. That matters because self-hosted LiveKit does not
  revoke a removed participant's token; tokens therefore live 2 minutes (LiveKit refreshes them for
  connected clients). At startup it deletes leftover rooms (every session died with the old process);
  on shutdown it ends every call.
  **A client that crashes leaves in seconds**: `LiveKitSignalRelay` reports every signalling connection
  opening and closing to `IVoiceSignalMonitor` (`VoiceService`), and a member whose last connection
  stays closed for `VoiceOptions.SignalLossGrace` (5 s) is dropped, but only the join whose connection
  closed. A resuming client reconnects within that time.
- **The signalling relay** — the one route that is not gRPC. Clients connect LiveKit's SDK to
  `/api/channels/voice/signal` on the server they already pin (mapped by `VoiceSignalRoutes` when a
  transport registers an `IVoiceSignalRelay`), and `LiveKitSignalRelay` forwards only `rtc`,
  `rtc/validate`, `rtc/v1` and `rtc/v1/validate` — one certificate, LiveKit's HTTP port stays private, and the relay refuses a token
  whose member Raindrop has not admitted to that room. Only LiveKit's media ports (UDP 7882, TCP 7881)
  face the internet. It reads one kind of message on the way to the client: ICE candidates LiveKit
  advertised on loopback (its default `--node-ip`) are pointed at the address the client reached
  Raindrop by (`LiveKitCandidateRewriter`, over `Protos/livekit_rtc.proto`), so a co-located LiveKit
  needs no address configured. Every other message is forwarded byte for byte.
- **The room API is binary Twirp.** `LiveKitRoomClient` posts `application/protobuf` with the RoomService
  messages vendored in `RaindropServer.Voice.LiveKit/Protos/` (copied from `livekit/protocol` at the
  commit the pinned `livekit/livekit-server` image uses — move the two together); only Twirp's error
  bodies are JSON, by the Twirp spec.
- **Calls are end-to-end encrypted** (`e2ee.voice.v1`): clients' LiveKit frame cryptor encrypts every
  frame with a key exported from the voice channel's MLS group (`raindrop/voice/v1`, slot `epoch mod
  16`), so LiveKit forwards media it cannot hear or see; tokens grant no data channel, so no key
  material crosses LiveKit. One key per call covers voice, camera and screen alike — LiveKit's shared-key
  provider holds one key per ring slot for the whole room, so there is no second label for video, and
  neither the camera nor screen sharing needed a crypto change. The server holds no key; see
  `docs/voice.md#end-to-end-encrypted-calls`.
- **Camera video** (`voice.video.v1`, advertised when a transport is configured and
  `voice.maximumCameraPublishers` is above zero): **the camera grant follows the camera being on, not
  the permission.** A join token names `microphone` only; `SetVoiceSelfState(camera_on: true)` checks
  `video`, counts the call's cameras against the cap inside `IVoiceStateStore.SetCameraAsync` (one
  whole decision, so two members racing for the last place cannot both win), and only then is `camera`
  added to the grant. A client that ignores a refusal still cannot send. See
  `docs/voice.md#camera-video`.
- **Screen sharing** (`voice.screen.v1`, advertised when a transport is configured and
  `voice.maximumScreenShares` is above zero) works the same way through
  `IVoiceStateStore.SetScreenShareAsync`. A share is a `screen` or a `window` (an enum on the wire,
  `ScreenShareKinds` names here); only a window may carry its own sound (`screen_share_audio` is never
  granted for a screen — the server cannot see what is captured, so the rule lives in the grant), and
  **that sound follows the right to speak**: refused while muted for everyone or lacking `speak`, and
  cleared mid-share when either happens. `SetVoiceSelfState` is the **whole state** — a client that
  leaves the share out of a mute toggle ends it. See `docs/voice.md#screen-sharing`.
- **One call per member per server**, enforced atomically by the state store; joining from a second
  device takes the call over; a leave names its channel and must come from the joining session.
- Anything slow (a role change re-checking every participant, telling LiveKit about a mute) goes
  through `VoiceWorkQueue`, because event handlers run inside the publish and session listeners inside
  the request. Deleting a voice channel ends its call best-effort — a LiveKit outage must not block it.

### Notifications

`RaindropServer/Notifications/` keeps, per account and per server (servers are independent, and the
server needs mutes to skip pushes), read markers, mutes and push targets, so every device of an account
agrees on what is unread. Full reference: [`docs/notifications.md`](docs/notifications.md). Capability
`notifications.v1` (`ServerIdentity.NotificationsCapability`; `ServerCli` advertises it only while
`notifications.enabled` is on, and `history.around.v1`, `HistoryAroundCapability`, always).
**Notifications are the owner's choice, off by default** (`NotificationOptions.Enabled`): off, the
capability is absent, `NotificationService` refuses every call with `notifications_disabled`
(`UNAVAILABLE`), nothing is stored or published (`OnMessageSentAsync` returns early), the handshake has no
`push_gateway_url` and nothing is pushed (`NotificationOptions.ActiveGateway`); a `pushGatewayUrl` set
while off is a configuration warning. `PushGatewayStartupCheck` (registered by `AddRaindropNotifications`)
GETs `<url>v1/health` when on with a URL: unreachable or one provider missing is a warning, non-200, not a
gateway or no provider an error; on without a URL a warning. **Notifications never carry message text** — messages
are end-to-end encrypted, and that is a product decision.

- `NotificationService` (rules) behind `NotificationGrpcService`. A marker is a `MessagePosition`
  `(sent_at, message_id)` in the timeline's order, and **only moves forward**. Each account has a floor,
  a marker with `channel_id` `Guid.Empty`, set at registration by `ReadFloorOnRegistration` or lazily
  the first time an older account asks; a channel without a marker of its own is read up to the floor.
  Sending a message advances the author's marker. `MarkServerRead` moves every visible text channel.
  `SetMute` takes a channel or the server (`NotificationScope.Server`, `Guid.Empty`) and an optional
  `until`. Changes go to the account's own streams only: `notifications.read_markers` and
  `notifications.mute`.
- `RegisterPushTarget` needs a device-bound session and `notifications.pushGatewayUrl` (and `notifications.enabled`).
  `PushDispatcher` is an `IServerEventHandler<ChannelMessage>` that queues and a `BackgroundService`
  that sends: to devices with no open event stream (`HasDeviceConnection`), whose account can see the
  channel, did not write the message, and has muted neither channel nor server. The payload is the
  proto3 JSON of `PushPayload` under AES-256-GCM with the device's `payload_key`
  (`nonce ‖ ciphertext ‖ tag`); the collapse id is an HMAC of the channel under that key. Reading a
  channel up to its newest message from others queues a `clear` push to the account's other devices.
  `HttpPushGateway` posts to `{gateway}/v1/push`; 410 deletes the target. The queue is bounded and
  lossy by design.
- `NotificationCleanup` deletes state when a channel is deleted, a member leaves, a device is revoked
  or an identity is reset.
- Stores: `IReadMarkerStore`, `INotificationMuteStore`, `IPushTargetStore`; tables
  `raindrop_read_markers`, `raindrop_notification_mutes`, `raindrop_push_targets`.
- Wiring: `AddRaindropNotifications(configure?)`, called by `AddRaindropServer` through its
  `configureNotifications` parameter.

### Events (push)

`RaindropServer/Events/` pushes every change to the clients allowed to see it, over the bidirectional
gRPC stream `EventService.Connect` — same `authorization` metadata as every call. Full reference:
[`docs/events.md`](docs/events.md). The server sends `ready` first (with the heartbeat interval), then a
`ServerEvent` per change, a typed `oneof`; the client sends `Heartbeat` every 20 s, `Resubscribe`
to get a fresh `ready` without reconnecting, and `SetPresence{visible}`. A stream opened with the header
`raindrop-presence: hidden` does not make its member online (a client following every server for
notifications opens these): `IEventConnection.Visible`, `IEventConnectionRegistry.VisibleUserIds()`
and `VisibilityChanged`, and `HasDeviceConnection` for pushes. The events `notifications.read_markers`
and `notifications.mute` reach only the member's own streams. Everything else a client does stays a unary call.

**Events are notifications, not a source of truth.** Each carries the full current state of what it
is about, so a client merges by id; nothing is replayed, and a client that reconnects waits for
`ready` and then re-reads. Audiences use the same `IPermissionResolver` as every call —
`ChannelService.AudienceFor(channel)` for anything inside a channel — so a hidden channel produces no
events at all.

This is built as replaceable seams because a **plugin SDK** will expose them, and new features should
follow the same shape: `IEventPublisher` (how anything announces a change; event types are open
strings inside the server, plugins prefix theirs), `IEventConnection` + `IEventConnectionRegistry` +
`IEventEncoder` (the transport seam — the gRPC stream in `RaindropServer.Grpc/Events/` is one
implementation; `ProtobufEventEncoder` maps each built-in name to its `oneof` case and carries a
plugin's protobuf payload as `PluginEvent`), `IServerEventHandler<T>` (in-process subscribers,
registered with `AddServerEventHandler<T, THandler>`), `IEventStreamListener` (told when a member's
first visible stream opens or last one closes or is hidden — presence), `Users/ISessionListener` (told when a member's
sessions change), and `Channels/Text/IMessageDeletionListener` (told *before* message text is destroyed
— not an event, and fail-closed), the voice seams in **Voice** above, and for files `IAttachmentStorage`
(where ciphertext is kept; a local folder by default), `IAttachmentPolicy` (enumerable: every policy
must accept an upload), `IAttachmentListener` (enumerable, told when a file is uploaded, sent or
removed) and `Channels/Text/IMessageAttachments` (how text channels hand files to whatever stores them).
`EventHub` is the default publisher and registry; it sends `ready` first, closes a stream whose session
ends (`session_ended`), renews an open stream's session, bounds each connection's queue (`too_slow` when
full), and closes everything on shutdown (`server_stopping`). `IEventConnectionRegistry.CloseUser(userId, reason)`
(default no-op, `EventHub` implements it) ends one member's streams, which is how a kick ends with
`removed_from_server`. A stream with no heartbeat for
`HeartbeatTimeout` ends as `connection_lost`. Publishing never fails or blocks the call that caused it.

Services publish **after** the write, from the library, so the console's `grant`/`revoke` reach
clients exactly like a call's.

### Database modules

`IDatabaseDriver` is the whole contract: a name, a store per kind of data (`IUserStore`,
`IChannelStore`, `IRoleStore`, `ITextMessageStore`, `IDeletedMessageStore`, `IVoiceMuteStore`, and
`IDeviceStore`, `IIdentityVaultStore`, `IAuthenticatorStore`, `IRecoveryStore`, `IIdentityReplacementStore`,
`IMlsGroupStore`, `IKeyPackageStore`, `IWelcomeStore`, `IMessageReportStore`, `IMessageUpdateStore`,
`IMessagePinStore`, `IChannelLayoutStore`, `IMemberBlockStore`, `IMemberProfileStore`, `IAttachmentStore`,
`IReadMarkerStore`, `INotificationMuteStore`, `IPushTargetStore`, `IServerBanStore` and `IInviteStore`, whose
factories have refusing default implementations so older drivers still load), idempotent baseline schema DDL (`EnsureSchemaAsync`), schema migrations (`GetSchemaStatusAsync`,
`MigrateSchemaAsync`; default bodies that do nothing, so a non-relational driver still loads), and its dev-only counterpart
`ResetSchemaAsync` (drops every table, refuses by default so an older driver still loads) — see
**Configuration** below for `database.wipeOnStartup`. Drivers
are discovered by `DatabaseDriverRegistry` from loaded assemblies, from `RaindropServer.Data.*.dll`
next to the executable, and from any `*.dll` in a `drivers/` folder — which is how a third-party
driver gets added without touching this repo. A driver is only *used* when the owner names it in
configuration, so a SQLite server never opens the Postgres or SQL Server libraries.

In practice a driver derives from `RelationalDatabaseDriver` and supplies three things: a
`DbConnection`, the DDL for its dialect, and — where the provider disagrees — how a timestamp is
bound to a parameter. Everything else is the `Relational*Store` family (`RelationalStore` holds the
ADO.NET plumbing they share), whose SQL stays inside the common subset of the three databases: named
`@parameters`, no dialect functions. Note that UUIDs are stored as 36-character text, not native GUID
columns, because the three databases disagree on GUID typing and byte order.

Byte-array parameters go through `RelationalStore.AddBytes`, which types them as binary even when null:
SQL Server rejects an untyped null for a `varbinary` column, where SQLite and PostgreSQL shrug.

`ITextMessageStore` has five default methods that refuse, like the factories: `ReadHistoryAfterAsync`
(history forward from a cursor), `FindLatestAsync` (the newest undeleted message, optionally leaving
out one author's — what unread is measured against), `PurgePlaintextAsync`, and `FindExpiredAsync` and
`RemoveAsync` (disappearing messages).

Two things could not stay in that common subset. The row limit message history needs: SQLite and
PostgreSQL take `LIMIT`, SQL Server wants `OFFSET … FETCH`, so it is asked of the driver through
`ApplyRowLimit`, which SQL Server overrides and the others inherit. And locking a row read to be
changed in the same transaction: under READ COMMITTED a plain `SELECT` locks nothing, so two writers
can both read the old row and the later write loses (read markers moved backwards on PostgreSQL and
SQL Server until CI first ran them there). `LockForUpdateTableHint` (SQL Server's
`WITH (UPDLOCK, HOLDLOCK)`, which also covers a row not there yet) and `LockForUpdateSuffix`
(PostgreSQL's `FOR UPDATE`) go into such a `SELECT`; SQLite needs neither, since one writer at a time
holds the file. A store that inserts when it found no row must still retry the duplicate key PostgreSQL
lets through (`RelationalReadMarkerStore.AdvanceAsync`).

Adding a driver: derive from `RelationalDatabaseDriver`, override `CreateConnection` and
`SchemaStatements` (as `protected override` — the base declares them `protected internal`), and give
it a unique `Name`. The tables are `raindrop_users`, `raindrop_channels`, `raindrop_text_messages`,
`raindrop_roles`, `raindrop_role_permissions` (a role's permissions, by name), `raindrop_member_roles`,
`raindrop_deleted_messages` (the owner-only archive of deleted
message text), `raindrop_permission_rollouts` (which one-time permission grants this database has had),
`raindrop_voice_mutes` (members muted for everyone), and for end-to-end encryption
`raindrop_user_identities`, `raindrop_devices`, `raindrop_identity_vaults`,
`raindrop_authenticators`, `raindrop_pending_recoveries` (devices waiting to be let in without an
authenticator code), and the delivery service's
`raindrop_mls_groups`, `raindrop_mls_commits`, `raindrop_mls_commit_devices`, `raindrop_mls_key_packages`,
`raindrop_mls_welcomes`, `raindrop_mls_group_resets`, `raindrop_mls_group_bans`,
`raindrop_encrypted_messages` and `raindrop_message_reports`, and `raindrop_attachments` (records of
encrypted files; the bytes live in `IAttachmentStorage`), and for notifications `raindrop_read_markers`,
`raindrop_notification_mutes` and `raindrop_push_targets` — everything after the first five added as new
tables, so existing databases gain them without an `ALTER`. The first real migrations add `raindrop_server_bans` (0001),
`raindrop_invites` and `raindrop_invite_uses` (0002), `raindrop_message_updates` (0004), `raindrop_message_pins` (0005),
`raindrop_channel_categories` plus `sort_order`, `category_id` and `topic` columns on `raindrop_channels` (0006),
`raindrop_member_blocks` plus `direct_a` and `direct_b` columns on `raindrop_channels` (0007),
`raindrop_member_profiles` (0008), `disappear_after_seconds` on `raindrop_channels` plus `expires_at` on
`raindrop_encrypted_messages` and `raindrop_message_updates` (0009), and status columns on
`raindrop_message_reports` (0010), and `raindrop_recovery_authorities`, `raindrop_displaced_authenticators`
plus `reset_at` and `reset_reason` on `raindrop_user_identities` (0011), and `raindrop_report_files` (0012).
The migration ledger is `raindrop_schema_migrations`.

`EnsureSchemaAsync` is the frozen **baseline**: it only creates what is missing, and its statement
lists (`SchemaStatements` in each driver) must never be edited again. Every schema change from now on
is a numbered `SchemaMigration` in `RaindropServer/Data/Migrations/` (listed in `SchemaMigrations.All`,
numbered 1, 2, 3… with no gaps) — see `docs/database-modules.md#schema-migrations`. `All` holds
`0001_server_bans`, `0002_invites`, `0003_clear_legacy_credentials` (sets every `password_hash` to
NULL and empties `raindrop_key_backups`, whose column and table stay because the baseline would recreate
them; **not reversible**, so going back to an older build needs a database backup), `0004_message_updates`,
`0005_message_pins`, `0006_channel_layout`, `0007_direct_messages`, `0008_member_profiles`,
`0009_disappearing_messages`, `0010_report_status`, `0011_identity_replacement`,
`0012_report_files` and `0013_erased_member_profiles` (deletes the profiles earlier builds left behind for erased
accounts) so far. Permissions are rows of names in `raindrop_role_permissions` (`role_id`, `permission`,
both the key) rather than a column: a new permission needs no schema change, and a name this build does
not know is kept in `RoleRecord.UnknownPermissions` (grants nothing, never sent, preserved on every
save). `raindrop_roles.permissions` is still a `bigint` written with the known bits so a downgraded
build works, and a role with no name rows is read from it — that is how older roles migrate, lazily,
written as names on their next save. Known limitation: edits made under an older build are not carried
back into the name rows after upgrading again.
The role table's `sort_order` column is spelled that way because `position` is a keyword in
PostgreSQL.

There are no foreign keys anywhere in the schema, `raindrop_member_roles` included — a message keeps
pointing at the UUID of an erased author, and the code, not the database, is what keeps rows
consistent. So deleting a role deletes its assignments explicitly.

### Wiring

- `AddRaindropServer(configureUsers?, configureChannels?, configureRoles?, configureEvents?,
  configureVoice?, configureAttachments?, configureE2ee?, configureNotifications?,
  configureRateLimits?)` registers the domain: rate limits, events, the user subsystem, roles, attachments, channels and every kind of channel this server
  can host, voice, E2EE, and notifications. No transport.
- `AddRaindropGrpc()` (in `RaindropServer.Grpc`) serves it: `AddGrpc` with `RaindropInterceptor` and the
  message limits, the `ProtobufEventEncoder`, and the route contributor mapping every service. Call it
  after `AddRaindropServer`.
- `AddRaindropAttachments(configure?)` registers `AttachmentService` (also the `IMessageAttachments` text
  channels use), the local-folder storage, the configured policy, the deletion listener, the maintenance
  sweep and the storage startup check. It runs **before** `AddRaindropChannels`, which otherwise fills in
  `NoMessageAttachments` (refuses every file).
- `AddRaindropEvents(configure?)` registers the publisher, the connection registry and the placeholder
  `ServerIdentity`. Every subsystem that publishes calls it itself; register your own `IEventPublisher`
  or `IEventConnectionRegistry` first to replace them.
- `AddRaindropRoles(configure?)` registers roles, the `IPermissionResolver` that reads them, and the
  `OwnerClaim` listener. `AddRaindropChannels` calls it, because channels own no permission rules of
  their own. Registering a different `IPermissionResolver` before this runs wins — everything here
  is `TryAdd`.
- `AddRaindropChannels(configure?)` registers the channel subsystem on its own. Each channel type is
  an `IChannelModule` registration here; that list is what decides which types can exist. It also
  registers the default `IMessageDeletionListener` (the archive), with `TryAddEnumerable`.
- `AddRaindropVoice(configure?)` registers the voice module, `VoiceService`, the in-memory state
  store, the background worker and `VoiceSignalRoutes`. `AddRaindropLiveKit(configure)` (in
  `RaindropServer.Voice.LiveKit`) registers the LiveKit transport and relay, and must run **before**
  `AddRaindropServer`, since the voice subsystem only fills in a transport when none is registered.
- `AddRaindropNotifications(configure?)` registers `NotificationService`, `PushDispatcher` (handler and
  hosted service, one object), the default `IPushGateway` (`HttpPushGateway`; register another first to
  replace it), `NotificationCleanup` and `ReadFloorOnRegistration`.
- `AddRaindropDatabase(options)` enables exactly one driver by name and registers its stores.
  Nothing is persisted until it is called.
- `InitializeRaindropDatabaseAsync()` creates missing tables, applies pending schema migrations
  **and seeds the two built-in roles**; call it before `ServerHost.Start` so all are in place before
  the first call. With `database.autoCreateSchema` off it only reads the schema status and refuses to
  start if the database is newer than the build or has pending migrations.
- `ServerHost.Start(services, options)` validates the options, builds the `WebApplication`
  (`ServerHost.Build`: Kestrel, every registered descriptor, every `IRouteContributor` mapped) and
  starts it on a background `Task.Run` so the calling thread stays free for the console loop. It is
  `IAsyncDisposable`, and exposes `Services` so the console can act through the same instances the
  services use rather than writing behind the running server's back. Tests call `Build` directly with
  `TestServer` swapped in.

### APIs

Every service, RPC and message is in `../RaindropProto/raindrop/v1/`; the per-domain docs carry the
tables and rules: [users](docs/users.md#user-api), [members](docs/members.md#member-api),
[roles](docs/roles-and-permissions.md#role-api), [channels](docs/channels.md#channel-api),
[messages](docs/messages.md#message-api), [voice](docs/voice.md#voice-api), [E2EE](docs/e2ee.md#api),
[attachments](docs/attachments.md#attachment-api), [notifications](docs/notifications.md#notification-api),
[events](docs/events.md). Every error reason is in
`../RaindropProto/docs/errors.md`.

`CompleteAuth` deliberately answers `invalid_credentials` for an unknown UUID or device as well as a bad signature, so
the API cannot be used to enumerate who is on the server. `UpdateRole` leaves out what it is not
changing (`optional` name and position, a `PermissionSet` wrapper — absent keeps, empty clears);
`AssignRole`/`UnassignRole` answer `changed: false` rather than an error when nothing changed. A channel
the caller may not see is `channel_not_found`, never forbidden. Uploads need `send_messages` and
`attach_files` in the channel and a bound session; downloads refuse everything unreachable as
`attachment_not_found`.


## Configuration

`ServerCli/raindrop.json` is copied next to the executable and read at startup; its sections are
`urls`, `tls`, `database`, `users`, `channels` (message length, history page sizes, plaintext and direct messages), `roles`,
`voice`, `attachments`, `notifications`, `dashboard` and `rateLimits`; environment variables override it, which is how the container is configured: `RAINDROP_URLS`,
`RAINDROP_DB_PROVIDER`, `RAINDROP_DB_CONNECTION_STRING`, `RAINDROP_DEV_WIPE_DATABASE`,
`RAINDROP_TLS_ENABLED` (only `true` is accepted),
`RAINDROP_TLS_CERTIFICATE_PATH`, `RAINDROP_TLS_CERTIFICATE_PASSWORD`, `RAINDROP_TLS_IDENTITY_KEY_PATH`,
`RAINDROP_VOICE_PROVIDER`, `RAINDROP_VOICE_STARTUP_CHECK`, `RAINDROP_LIVEKIT_API_URL`, `RAINDROP_LIVEKIT_API_KEY`,
`RAINDROP_LIVEKIT_API_SECRET`, `RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET`, `RAINDROP_ATTACHMENTS_ENABLED`,
`RAINDROP_ATTACHMENTS_PATH`, `RAINDROP_ATTACHMENTS_MAX_MB`, `RAINDROP_NOTIFICATIONS_ENABLED`, `RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL`, `RAINDROP_DASHBOARD_ENABLED`,
`RAINDROP_DASHBOARD_URL`, `RAINDROP_DASHBOARD_ALLOWED_NETWORKS` (comma-separated CIDRs),
`RAINDROP_DASHBOARD_CREDENTIALS_PATH`, `RAINDROP_RATE_LIMITS_ENABLED`, `RAINDROP_REGISTRATION`.

`users.registration` is `open` (the default) or `invite` (a new account needs an invite code; anything else is a
configuration error, `RAINDROP_REGISTRATION`), and `GetServerInfo` sends it. `users.maximumKickDays` (30;
`UserOptions.MaximumKickDuration`, 1 hour to 365 days) caps how long a kick may last. See
`docs/configuration.md` and **Members**.

`rateLimits` (`RateLimitsConfig`, [`docs/configuration.md`](docs/configuration.md#ratelimits)) bounds
signed-in calls per **account**, not per device: `AccountRateLimiter` keeps an in-memory token bucket per
(account, class) that refills lazily and is swept when idle and full, so signing in again does not refill
it. The classes (`RateLimitPolicies`) are `messages`, `uploads`, `changes` and `default`, each a `burst`
and `perMinute`; a refusal is `rate_limited` (`RESOURCE_EXHAUSTED`) with a `RetryInfo`. The anonymous
per-address limit (`RequestThrottle`, `anonymousRequestsPerMinute`) covers `BeginAuth`, `CompleteAuth`,
`RequestRecovery`, `GetSealedRoot`, `GetRecoveryAuthority`, `StartPairing`, `CheckUsername` and
`GetUserStatus`; `GetServerInfo` and `TakePairingApproval` are not counted.

The `attachments` section is `enabled`, `storagePath` (relative to the executable; back it up with the
database), `maximumFileSizeMegabytes` and `maximumFileSizeMegabytesByExtension` (a map, e.g.
`{ "mp4": 500 }` — `ServerConfig`'s strict walker treats a `Dictionary<string, T>` setting's keys as the
owner's and checks only its values), `allowedExtensions` (null = any), `blockedExtensions` (always wins;
defaults to programs such as `exe`), `allowFilesWithoutExtension`, `maximumFilesPerMessage`,
`pendingUploadExpiryHours`, `maximumPendingUploadsPerMember`, and `preview` (`extensions` clients show
inline, `autoLoadMaximumMegabytes`). `AttachmentOptions.Validate` reports malformed extensions (`.png`,
`PNG`), an extension both allowed and blocked, a size override or preview for a type never accepted,
and limits that contradict each other. See `docs/configuration.md#attachments`.

The `notifications` section is `enabled` (false: the owner's choice, see Notifications) and `pushGatewayUrl`
(the owner's own [push gateway](docs/push-gateway.md) phone pushes go through; null means no pushes, and it must be https unless loopback) and `pushTimeoutSeconds` (10).
The queue size and retry count are on `NotificationOptions` only. See `docs/configuration.md#notifications`.

`database.wipeOnStartup` (`RAINDROP_DEV_WIPE_DATABASE`) is **development only**: when set, every
Raindrop table is dropped (`IDatabaseDriver.ResetSchemaAsync`, implemented once generically in
`RelationalDatabaseDriver` for all three shipped drivers via `DROP TABLE IF EXISTS`) before
`EnsureSchemaAsync` recreates them — `InitializeRaindropDatabaseAsync` runs this before schema
creation and logs it loudly. No confirmation, no undo; `DatabaseOptions.Validate` reports it as a
warning whenever it's on. `docker-compose.yml` wires it into the `server` service, off by default —
see `docs/local-development-and-docker.md#wiping-the-database-on-every-start`.

The `voice` section is `provider` (`livekit`, or null for no voice — the default when it is left out, and what
the shipped `raindrop.json` has, with no key or secret; `docker-compose.yml` sets all three), `maximumParticipants`,
`maximumCameraPublishers` (how many cameras one call carries at once; 0 switches camera video off and
withdraws `voice.video.v1`), `maximumScreenShares` (how many shares one call carries at once, 2 by
default; 0 switches screen sharing off and withdraws `voice.screen.v1`), `maximumScreenShareHeight`
(480/720/1080) and `maximumScreenShareFrameRate` (15/24/30/60) — the best a share may be sent at,
advertised in `GetVoiceStatus` and **honoured by clients rather than enforced**, since the server never
sees a call's encrypted media; any other value is a startup error,
`startupCheck` (`off`/`warn`/`require`) and `livekit` (`apiUrl`, a private address clients never reach;
`apiKey`; `apiSecret`; `allowWeakSecret`). `livekit` with a missing key or secret is a startup error.

**There is no shipped LiveKit secret, and no `--dev` mode behind it.** `docker-compose.yml` runs
`livekit/livekit-server` from `livekit.yaml` with `LIVEKIT_KEYS` built from `LIVEKIT_API_KEY` /
`LIVEKIT_API_SECRET` in `.env`, and Raindrop must be given the same pair. `apiSecret` is generated
(`openssl rand -base64 48`), and `LiveKitOptions` refuses anything that is not a secret: shorter than
32 characters, one of LiveKit's own dev values, a placeholder nobody substituted, or long without
being varied. `allowWeakSecret` (`RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET`) downgrades those refusals to a
warning — it is the escape hatch for a throwaway LiveKit on your own machine, and nothing writing
about voice should present it as the ordinary way to run one.

**Everything in the file is validated before the server listens, and every problem is reported at
once** rather than one per restart. Each component validates its own settings by taking a
`ConfigurationReport` (`RaindropServer/Configuration/`) — `DatabaseOptions`, `UserOptions`,
`ChannelOptions`, `RoleOptions`, `VoiceOptions`, `LiveKitOptions`, `AttachmentOptions`,
`NotificationOptions`, `RateLimitOptions`, `DashboardOptions`, `ServerHostOptions` — while
`ServerConfig.Load` checks the file itself: JSON that does not parse, a setting this build does not
have (an error, with the nearest real name suggested, because the deserializer would silently ignore
it and leave a default nobody chose), a value of the wrong kind, and `RAINDROP_*` variables that are
empty, malformed or misspelled. What can only be found out by asking is an `IStartupCheck`, run by
`services.RunRaindropStartupChecksAsync()` after registration and before the port opens; a plugin
registers its own with `AddStartupCheck<T>()`. This build ships four: `AttachmentStorageStartupCheck`,
`PushGatewayStartupCheck`, `DashboardStartupCheck` and `LiveKitStartupCheck`. The last checks that
LiveKit's host resolves, it answers, it is LiveKit, it accepts this server's key and secret, and its
clock is within 30 seconds of ours. `voice.startupCheck` decides whether an *unreachable* media
server is a warning or a refusal to start; credentials it actively refuses are an error either way,
since waiting cannot fix them. See `docs/configuration.md` and `docs/voice.md`.

Connection string examples per provider:

- `sqlite` — `Data Source=raindrop.db`
- `postgres` — `Host=localhost;Port=5432;Database=raindrop;Username=raindrop;Password=…`
- `sqlserver` — `Server=localhost,1433;Database=raindrop;User Id=raindrop;Password=…;TrustServerCertificate=True`

The `roles` section is `defaultMemberPermissions` (permission *names*, seeding the `everyone` role
the first time this server runs and never afterwards), and `firstMemberBecomesOwner`. The
obsolete `channelCreatorModeratesOwnChannels` is still accepted but only produces a warning, as does
`users.minimumPasswordLength` (there are no passwords). A permission name this build does not have is a startup error naming the
setting, rather than a role that silently grants less than the owner meant.

Relative TLS certificate paths resolve against the executable's directory; the SQLite path is
relative to the working directory. TLS cannot be switched off: `tls.enabled: false` and any `http://`
URL are startup errors (the setting is still read so an older file loads). A reverse proxy in front
of the server has to pass TLS through rather than terminate it.

## Docker Compose: the whole stack, or just its components

`docker-compose.yml`'s `server` service builds and runs the server itself (`ServerCli/Dockerfile`),
wired by default to `postgres` and `livekit` — `depends_on` starts both automatically:

```bash
cp .env.example .env   # then set POSTGRES_PASSWORD and LIVEKIT_API_SECRET
docker compose up -d server
```

`postgres`, `sqlserver` and `livekit` can also run on their own, for `dotnet run` development against
a real database instead of the default SQLite, or a LiveKit sidecar for voice calls (configured by
`livekit.yaml`, key and secret from `LIVEKIT_API_KEY`/`LIVEKIT_API_SECRET` in `.env`; the server
refuses `--dev` credentials; the image is pinned to the release whose RoomService messages
`RaindropServer.Voice.LiveKit/Protos/` holds). `docker compose up -d livekit`, then run with
`RAINDROP_VOICE_PROVIDER=livekit` and the *same* pair as `RAINDROP_LIVEKIT_API_KEY` /
`RAINDROP_LIVEKIT_API_SECRET` — LiveKit rejects everything signed with any other secret;
`LIVEKIT_NODE_IP` in `.env` is the address LiveKit advertises for audio. Leave it at 127.0.0.1: the
relay rewrites loopback ICE candidates to the address each client reached Raindrop by, so phones and
other computers need nothing set; only a LiveKit on another address needs it.

```bash
cp .env.example .env   # then set real passwords
docker compose up -d postgres      # or: sqlserver
```

Each service bind-mounts its data to `./data/<service>` on the host (gitignored), so `docker compose
down` — even `down -v` — and image updates never lose it; only deleting `./data` does. Point a
`dotnet run` server at whichever one is running:

```bash
RAINDROP_DB_PROVIDER=postgres RAINDROP_DB_CONNECTION_STRING="Host=localhost;Port=5432;Database=raindrop;Username=raindrop;Password=<POSTGRES_PASSWORD>" dotnet run --project ServerCli
```

```bash
RAINDROP_DB_PROVIDER=sqlserver RAINDROP_DB_CONNECTION_STRING="Server=localhost,1433;Database=raindrop;User Id=sa;Password=<MSSQL_SA_PASSWORD>;TrustServerCertificate=True" dotnet run --project ServerCli
```

The SQL Server image is amd64-only; on Apple Silicon it runs under emulation (`platform:
linux/amd64` in the compose file) — slow but correct. `mcr.microsoft.com/azure-sql-edge` is a
native-arm64 alternative that speaks the same TDS protocol, if you'd rather swap images than eat the
emulation cost.
