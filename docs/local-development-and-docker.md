# Local development & Docker

Running the server on your own machine: directly with `dotnet run`, or the whole stack with Docker Compose. It also
covers the tests, local databases, LiveKit for voice, and building the image. To put the server on another machine, see
[Deploying to a server](deployment.md).

## Contents

- [Running the CLI directly](#running-the-cli-directly)
  - [Tests](#tests)
  - [Calling the server by hand](#calling-the-server-by-hand)
- [Running the whole stack with Docker Compose](#running-the-whole-stack-with-docker-compose)
  - [The dashboard](#the-dashboard)
  - [Another database](#another-database)
- [Wiping the database on every start](#wiping-the-database-on-every-start)
- [Local databases via Docker](#local-databases-via-docker)
- [LiveKit, for voice channels](#livekit-for-voice-channels)
  - [With Docker](#with-docker)
  - [Without Docker](#without-docker)
  - [Addresses and ports](#addresses-and-ports)
  - [Testing with the LiveKit CLI](#testing-with-the-livekit-cli)
- [Building the Docker image](#building-the-docker-image)

## Running the CLI directly

The server builds against the wire protocol in the sibling RaindropProto checkout, so keep `../RaindropProto` next to
this repository. `dotnet build` fails with a message saying so when it is missing. From the repository root:

```bash
dotnet build
dotnet run --project ServerCli
```

The shipped `raindrop.json` uses SQLite and leaves voice off; see [LiveKit, for voice channels](#livekit-for-voice-channels)
to switch it on. The console commands available once it is running are in
[Configuration](configuration.md#the-owner-console).

### Tests

```bash
dotnet test
```

This runs two xUnit projects, `RaindropServer.Tests` and `PushGateway.Tests` (the [push gateway](push-gateway.md) in
memory, with fake APNs and FCM). `RaindropServer.Tests` covers:

- the whole server in memory, called through a real gRPC client (`GrpcTests.cs`): who may call what, how a refusal
  arrives, the event stream, streamed uploads and downloads
- the MLS envelope parser and device certificates, against real fixtures from the Rust core
  (`RaindropServer.Tests/Fixtures/*.hex`)
- Ed25519 (RFC 8032 vectors) and the server identity key
- the stores under real concurrency: racing commits for one epoch, racing key-package claims, history paging across
  plaintext and encrypted messages
- the delivery-service and device-service rules, resetting a broken group, device sign-in, account recovery and
  replacing an identity
- messages: edits and reactions, pins, disappearing messages, typing, attachments, and reports with their files
- channels, direct messages, roles, profiles, kicks, bans and invites, and notifications
- configuration, rate limits, and the owner dashboard
- stopping the server (`ConsoleTests.cs`): `ServerCli` as a process of its own, stopped by `SIGINT`, `SIGTERM` and
  `quit`, with and without a console
- LiveKit option validation, the LiveKit startup check, and rewriting ICE candidates
- [schema migrations](database-modules.md#tests)

Store tests run on SQLite, and also on PostgreSQL and SQL Server when `RAINDROP_TEST_POSTGRES` or
`RAINDROP_TEST_SQLSERVER` holds a connection string. The docker-compose services will do.
[CI](ci-and-releases.md#jobs) runs all three.

End-to-end tests against a running server, with the real client, are in
[RaindropClient](../../RaindropClient/docs/architecture.md#tests-against-real-servers). They build this server themselves.

### Calling the server by hand

Everything a client says is [gRPC](grpc-services.md), so use [`grpcurl`](https://github.com/fullstorydev/grpcurl)
(`brew install grpcurl`). The server presents a self-signed certificate by default (see
[Transport security](transport-security.md)), so pass `-insecure`. It serves no reflection, so point `grpcurl` at the
protos:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/server.proto localhost:5001 raindrop.v1.ServerService/GetServerInfo
```

Signing in needs a device key (`BeginAuth`, then `CompleteAuth` with a signature and certificate), so grpcurl cannot do
it by hand. Sign in with the client, or with a test helper such as `GrpcServer.SignInAsync` in `RaindropServer.Tests`.
There are no passwords.

Authenticated calls carry the token the sign-in returned:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/members.proto -H "authorization: Bearer <token>" localhost:5001 raindrop.v1.MemberService/ListMembers
```

The first UUID to register [owns the server](roles-and-permissions.md#the-two-built-in-roles), so its token is the one
that can create roles:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/roles.proto -H "authorization: Bearer <owner token>" -d '{"name":"Moderator","permissions":["manage_messages","rename_channels"]}' localhost:5001 raindrop.v1.RoleService/CreateRole
```

The event stream is bidirectional. `-d @` reads frames from stdin, so a heartbeat followed by a pause keeps it open long
enough to watch events arrive:

```bash
(echo '{"heartbeat":{}}'; sleep 30) | grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/events.proto -H "authorization: Bearer <token>" -d @ localhost:5001 raindrop.v1.EventService/Connect
```

A refusal shows its status and a details entry whose `ErrorInfo.reason` is the code. `grpcurl` prints it as raw bytes
unless googleapis' `google/rpc/error_details.proto` is on its import path.

[Users](users.md), [Channels](channels.md) and [Messages](messages.md) describe those services' RPCs.

## Running the whole stack with Docker Compose

The `server` service in `docker-compose.yml` runs the server itself, built from
[`ServerCli/Dockerfile`](../ServerCli/Dockerfile) and wired to Postgres and LiveKit by default:

```bash
cp .env.example .env   # then set POSTGRES_PASSWORD and LIVEKIT_API_SECRET
docker compose up -d server
```

`depends_on` brings up `postgres` (waiting for it to report healthy) and `livekit` automatically, so this one command is
enough for a working server with voice channels.

The server's TLS certificate and identity key [must survive restarts](transport-security.md#consequences). They are
bind-mounted to `./data/server`, with the encrypted attachments and the dashboard's account file beside them.

### The dashboard

The [owner dashboard](dashboard.md) is published on port 5002. Set `RAINDROP_DASHBOARD_PUBLISH` in `.env` to change that
or bind it to one address. Its first setup code is printed when the server starts:

```bash
docker compose logs server | grep "Dashboard setup code"
```

Then open `https://localhost:5002`. Inside the container it shows the container's own figures, under a "Running inside
Docker" banner, rather than the machine's.

### Another database

The compose file fixes the server's provider and connection string, so setting `RAINDROP_DB_PROVIDER` in your shell or
in `.env` does not change them. Override the `server` service's `environment` in a `docker-compose.override.yml`. For
SQLite:

```yaml
services:
  server:
    environment:
      RAINDROP_DB_PROVIDER: sqlite
      RAINDROP_DB_CONNECTION_STRING: "Data Source=/app/data/raindrop.db"
```

`docker compose up -d server` still starts `postgres` and `livekit`, because of `depends_on`. Add `--no-deps` to start
the server alone. Voice channels then cannot be [joined](voice.md) until a LiveKit runs. Compose still wants the
passwords in `.env` set, even for services it does not start.

For SQL Server, point the same two variables at the `sqlserver` service, with a connection string like
[the one below](#local-databases-via-docker) but `Server=sqlserver,1433`, and start it explicitly:
`docker compose up -d sqlserver server`.

## Wiping the database on every start

`database.wipeOnStartup` (`RAINDROP_DEV_WIPE_DATABASE`) drops every Raindrop table before the schema is created again.
It is for development only, with no confirmation and no undo. Use it when you want a guaranteed-empty database each time
the server starts, without deleting rows by hand or recreating a container.

The `server` service passes it through, off by default. Set it in `.env`, or on the command line:

```bash
RAINDROP_DEV_WIPE_DATABASE=true docker compose up -d server
```

The server logs `[raindrop] database.wipeOnStartup is set — dropping every table before it starts.` and the startup
configuration report says the same. Leave it `false` (the default) once the data matters. There is deliberately no
second flag or confirmation prompt, just as `RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET` has none; the name itself is the
warning. [`deploy.sh`](deployment.md#what-is-refused) refuses to deploy while it is on.

See [Configuration](configuration.md#database) and [Database modules](database-modules.md#the-contract).

## Local databases via Docker

Postgres and SQL Server can also run on their own, for developing with `dotnet run` against a real database instead of
the default SQLite:

```bash
cp .env.example .env   # then set real passwords
docker compose up -d postgres      # or: sqlserver
```

Each service bind-mounts its data to `./data/<service>` on the host (gitignored). `docker compose down`, even `down -v`,
and image updates never lose it; only deleting `./data` does.

Point the server at whichever one is running:

```bash
RAINDROP_DB_PROVIDER=postgres \
RAINDROP_DB_CONNECTION_STRING="Host=localhost;Port=5432;Database=raindrop;Username=raindrop;Password=<POSTGRES_PASSWORD>" \
dotnet run --project ServerCli
```

```bash
RAINDROP_DB_PROVIDER=sqlserver \
RAINDROP_DB_CONNECTION_STRING="Server=localhost,1433;Database=raindrop;User Id=sa;Password=<MSSQL_SA_PASSWORD>;TrustServerCertificate=True" \
dotnet run --project ServerCli
```

The SQL Server image is amd64-only. On Apple Silicon it runs under emulation (`platform: linux/amd64` in the compose
file), which is slow but correct. `mcr.microsoft.com/azure-sql-edge` is a native-arm64 alternative that speaks the same
TDS protocol, if you would rather swap images.

## LiveKit, for voice channels

Voice calls need a LiveKit media server beside Raindrop ([Voice](voice.md)).

### With Docker

The same compose file runs one from [`livekit.yaml`](../livekit.yaml), with its key pair taken from `.env`. It does not
use LiveKit's `--dev` mode: Raindrop refuses the `devkey` / `secret` pair of that mode, and any secret under 32
characters. Generate one:

```bash
cp .env.example .env
openssl rand -base64 48
```

Put that value in `.env` as `LIVEKIT_API_SECRET`, then start LiveKit:

```bash
docker compose up -d livekit
```

Raindrop needs the same key and secret, since it signs the join tokens LiveKit checks:

```bash
RAINDROP_VOICE_PROVIDER=livekit \
RAINDROP_LIVEKIT_API_KEY=raindrop \
RAINDROP_LIVEKIT_API_SECRET=<the same secret> \
dotnet run --project ServerCli
```

They can also go in `raindrop.json`, as `voice.provider` and `voice.livekit`; the environment variables keep the secret
out of the file.

A mismatch is caught before the server listens. `LiveKitStartupCheck` asks LiveKit whether it accepts this key and
secret, and refused credentials stop startup whatever `voice.startupCheck` says. That setting is for a LiveKit that
cannot be reached: `warn` (the default) starts anyway, `require` refuses to.

### Without Docker

`brew install livekit`, then run it with the same pair:

```bash
LIVEKIT_KEYS="raindrop: <the same secret>" livekit-server --bind 0.0.0.0 --node-ip 127.0.0.1
```

`livekit-server --dev` works too, but only if Raindrop is also given `RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET=true` alongside
`devkey` / `secret`. That is for a throwaway local server, never for one anybody else connects to.

### Addresses and ports

`LIVEKIT_NODE_IP` in `.env` is the address LiveKit tells clients to send audio to. Docker cannot work it out from inside
the container, and nothing has to. Leave it at `127.0.0.1`: Raindrop's signalling relay points each client's ICE
candidates at the address that client reached Raindrop by, so a phone that connected to `192.168.1.20` is told to send
its audio to `192.168.1.20`. Set it only when clients reach LiveKit at a different address from Raindrop's.

Port 7880 (the API and signalling) is published on loopback only, because clients reach it through Raindrop's relay and
never directly. 7881/TCP and 7882/UDP carry the media and are what clients connect to.

### Testing with the LiveKit CLI

The LiveKit CLI (`lk`, from `brew install livekit-cli`) helps when testing without a second client. `lk room list` and
`lk room participants list <room>`, with `--url http://localhost:7880 --api-key raindrop --api-secret <the same secret>`,
show what LiveKit thinks is going on. That is what Raindrop's reconciler compares itself with.

## Building the Docker image

`docker compose build server` does this for you. To build it directly, use the repository root as the context for
[`ServerCli/Dockerfile`](../ServerCli/Dockerfile), since it copies the sibling projects and `.dockerignore` is there. It
also needs the wire protocol as a second, named build context, `raindrop_proto`, which `docker-compose.yml` passes as
`additional_contexts` (Compose 2.17 or newer):

```bash
docker build -f ServerCli/Dockerfile --build-context raindrop_proto=../RaindropProto -t raindrop-server .
```

Configure the running container through the
[`RAINDROP_*` environment variables](configuration.md#environment-variable-overrides). There is no need to bake or mount
a `raindrop.json` unless you want to.

Three things matter for containers:

- The TLS certificate and identity key must live on a [mounted volume](transport-security.md#consequences). A container's
  own filesystem does not outlive it, so they would be generated again, with a new fingerprint, whenever it is recreated.
- `ServerHostOptions.ShutdownTimeout` bounds [shutdown](architecture-overview.md#shutdown) to five seconds, well inside
  the ten seconds `docker stop` allows before it resorts to `SIGKILL`.
- A container started without a TTY skips the interactive console and waits for `SIGINT`/`SIGTERM` instead (see
  [Configuration](configuration.md#without-a-tty)).
