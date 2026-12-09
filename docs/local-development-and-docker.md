# Local development & Docker

## Running the CLI directly

From the repository root:

```bash
dotnet build
dotnet run --project ServerCli
```

Tests are in `RaindropServer.Tests` (xUnit):

```bash
dotnet test
```

They cover:
- the MLS envelope parser and device certificates, against real fixtures from the Rust core
  (`RaindropServer.Tests/Fixtures/*.hex`)
- Ed25519 (RFC 8032 vectors) and the server identity key
- the stores under real concurrency: racing commits for one epoch, racing key-package claims, history
  paging across plaintext and encrypted messages
- the delivery-service and device-service rules
- LiveKit option validation

Store tests run on SQLite, and also on PostgreSQL and SQL Server when `RAINDROP_TEST_POSTGRES` or
`RAINDROP_TEST_SQLSERVER` holds a connection string (the docker-compose services will do). End-to-end
tests against a running server, with the real Rust core, are in the client:
`RaindropClient/test/integration/`.

The server builds against the wire protocol in the sibling RaindropProto checkout: keep
`../RaindropProto` next to this repository. `dotnet build` fails with a message saying so when it is
missing.

Everything a client says is gRPC (see [gRPC services](grpc-services.md)), so call the server by hand
with [`grpcurl`](https://github.com/fullstorydev/grpcurl) (`brew install grpcurl`). It presents a
self-signed certificate by default (see [Transport security](transport-security.md)), so pass
`-insecure`, and point `grpcurl` at the protos, because the server serves no reflection:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/server.proto localhost:5001 raindrop.v1.ServerService/GetServerInfo
```

Signing in needs a device key (`BeginAuth`, then `CompleteAuth` with a signature and certificate), so
grpcurl cannot do it by hand; sign in with the client, or with a test helper such as
`GrpcServer.SignInAsync` in `RaindropServer.Tests`. There are no passwords.

Authenticated calls carry the token the sign-in returned:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/members.proto -H "authorization: Bearer <token>" localhost:5001 raindrop.v1.MemberService/ListMembers
```

The first UUID to register owns the server (see
[Roles & permissions](roles-and-permissions.md#the-two-built-in-roles)), so its token is the one that
can create roles:

```bash
grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/roles.proto -H "authorization: Bearer <owner token>" -d '{"name":"Moderator","permissions":["manage_messages","rename_channels"]}' localhost:5001 raindrop.v1.RoleService/CreateRole
```

The event stream is bidirectional. `-d @` reads frames from stdin, so a heartbeat followed by a pause
keeps it open long enough to watch events arrive:

```bash
(echo '{"heartbeat":{}}'; sleep 30) | grpcurl -insecure -import-path ../RaindropProto -proto raindrop/v1/events.proto -H "authorization: Bearer <token>" -d @ localhost:5001 raindrop.v1.EventService/Connect
```

A refusal shows its status and a details entry. Its `ErrorInfo.reason` is the code (`grpcurl` prints
it as raw bytes unless googleapis' `google/rpc/error_details.proto` is on its import path).

See [Users](users.md), [Channels](channels.md) and [Messages](messages.md) for every RPC, and
[Configuration](configuration.md#the-owner-console) for the console commands available once it's
running.

## Running the whole stack with Docker Compose

`docker-compose.yml`'s `server` service runs the server itself — built from
[`ServerCli/Dockerfile`](../ServerCli/Dockerfile) — wired to Postgres and LiveKit by default:

```bash
cp .env.example .env   # then set POSTGRES_PASSWORD and LIVEKIT_API_SECRET
docker compose up -d server
```

`depends_on` brings up `postgres` (waiting for it to report healthy) and `livekit` automatically, so
this one command is enough for a working server with voice channels. The server's own TLS certificate
and identity key — which must survive restarts, see
[Transport security](transport-security.md#consequences) — are bind-mounted to `./data/server`, with
the [owner dashboard](dashboard.md)'s account file beside them.

The dashboard is published on port 5002 (`RAINDROP_DASHBOARD_PUBLISH` in `.env` to change it or bind it
to one address). Its first setup code is printed when the server starts:

```bash
docker compose logs server | grep "Dashboard setup code"
```

Then open `https://localhost:5002`. Inside the container it shows the container's own figures under a
"Running inside Docker" banner rather than the machine's.

To run against SQLite instead (no database container at all), override the `server` service's
`environment` in a `docker-compose.override.yml` or on the command line:

```bash
RAINDROP_DB_PROVIDER=sqlite RAINDROP_DB_CONNECTION_STRING="Data Source=/app/data/raindrop.db" \
docker compose up -d server
```

(This still starts `livekit` unless you also drop `depends_on: livekit` and `RAINDROP_VOICE_PROVIDER`
in an override file — voice channels just won't be joinable without it, per
[Voice](voice.md).) To run against SQL Server, point `RAINDROP_DB_PROVIDER` /
`RAINDROP_DB_CONNECTION_STRING` at the `sqlserver` service the same way Postgres is wired below, and
start it explicitly: `docker compose up -d sqlserver server`.

## Wiping the database on every start

`database.wipeOnStartup` (`RAINDROP_DEV_WIPE_DATABASE`) drops every Raindrop table before the schema
is (re)created — **development only**, no confirmation, no undo. It's useful when you're iterating on
something and want a guaranteed-empty database each time the server starts, without hand-deleting
rows or recreating a container.

It's wired into the `server` service, off by default:

```bash
RAINDROP_DEV_WIPE_DATABASE=true   # in .env, or on the command line
docker compose up -d server
```

The server logs `[raindrop] database.wipeOnStartup is set — dropping every table before it starts.`
and the startup configuration report says the same, so it's never silent. Leave it `false` (the
default) the moment the data matters — there's deliberately no second flag or confirmation prompt
protecting it, the same way `RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET` isn't gated further; the name itself
(`RAINDROP_DEV_WIPE_DATABASE`) is the warning. See
[Configuration](configuration.md#database) and [Database modules](database-modules.md#the-contract).

## Local databases via Docker

Postgres and SQL Server can also run on their own, for developing with `dotnet run` against a real
database instead of the default SQLite:

```bash
cp .env.example .env   # then set real passwords
docker compose up -d postgres      # or: sqlserver
```

Each service bind-mounts its data to `./data/<service>` on the host (gitignored), so `docker compose
down` — even `down -v` — and image updates never lose it; only deleting `./data` does.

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

The SQL Server image is amd64-only; on Apple Silicon it runs under emulation
(`platform: linux/amd64` in the compose file) — slow but correct.
`mcr.microsoft.com/azure-sql-edge` is a native-arm64 alternative that speaks the same TDS protocol, if
you'd rather swap images than eat the emulation cost.

## LiveKit, for voice channels

Voice calls need a LiveKit media server beside Raindrop ([Voice](voice.md)). The same compose file
runs one from [`livekit.yaml`](../livekit.yaml), with its key pair taken from `.env` — **not** in
LiveKit's `--dev` mode. Raindrop refuses `--dev`'s `devkey` / `secret` pair (and any secret under 32
characters), so there is no shared default to forget to change: generate one.

```bash
cp .env.example .env
openssl rand -base64 48
```

Put that value in `.env` as `LIVEKIT_API_SECRET`, then start the server:

```bash
docker compose up -d livekit
```

Raindrop needs the *same* key and secret, since it signs the join tokens LiveKit checks:

```bash
RAINDROP_VOICE_PROVIDER=livekit \
RAINDROP_LIVEKIT_API_KEY=raindrop \
RAINDROP_LIVEKIT_API_SECRET=<the same secret> \
dotnet run --project ServerCli
```

They can also go in `raindrop.json` under `voice.livekit`; the environment variables keep the secret
out of the file. A mismatch is caught before the server listens: `LiveKitStartupCheck` asks LiveKit
whether it accepts this key and secret, and credentials LiveKit refuses stop startup whatever
`voice.startupCheck` says. An unreachable LiveKit is the softer case that setting governs —
`warn` (the default) starts anyway, `require` refuses to.

Without Docker, `brew install livekit` and then run it with the same pair:

```bash
LIVEKIT_KEYS="raindrop: <the same secret>" livekit-server --bind 0.0.0.0 --node-ip 127.0.0.1
```

`livekit-server --dev` works too, but only if Raindrop is also given
`RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET=true` alongside `devkey` / `secret` — an escape hatch for a
throwaway local server, never for one anybody else connects to.

`LIVEKIT_NODE_IP` in `.env` is the address LiveKit tells clients to send audio to. Docker cannot work
it out from inside the container, and nothing has to: leave it at `127.0.0.1`, and Raindrop's
signalling relay points each client's ICE candidates at the address that client reached Raindrop by — a
phone that connected to `192.168.1.20` is told to send its audio to `192.168.1.20`. Set it only when
LiveKit runs somewhere clients reach at a different address from Raindrop's. Port 7880 (the API and signalling) is
published on loopback only: clients reach it through Raindrop's relay, never directly. 7881/TCP and
7882/UDP carry the media and are what clients connect to.

The LiveKit CLI (`lk`, from `brew install livekit-cli`) is handy for testing without a second client:
`lk room list` and `lk room participants list <room>` against `--url http://localhost:7880 --api-key
raindrop --api-secret <the same secret>` show what LiveKit thinks is going on, which is what
Raindrop's reconciler compares itself with.

## Building the Docker image

`docker compose build server` does this for you (see above). Built directly,
[`ServerCli/Dockerfile`](../ServerCli/Dockerfile) is built from the **repository root** as context,
since it references `../.dockerignore`. It also needs the wire protocol as a second, named build
context, `raindrop_proto`, which `docker-compose.yml` passes as `additional_contexts` (Compose 2.17 or
newer):

```bash
docker build -f ServerCli/Dockerfile --build-context raindrop_proto=../RaindropProto -t raindrop-server .
```

Configure the running container entirely through the `RAINDROP_*` environment variables in
[Configuration](configuration.md#environment-variable-overrides) — there's no need to bake or mount a
`raindrop.json` unless you want to.

Two things that matter for containers specifically, both covered in more depth elsewhere:

- **The TLS certificate must live on a mounted volume** (see
  [Transport security](transport-security.md#consequences)) — an ephemeral container filesystem
  would regenerate it, and a new fingerprint, on every restart.
- **Shutdown is bounded to five seconds** by `ServerHostOptions.ShutdownTimeout` (see
  [Architecture overview](architecture-overview.md#shutdown)), well inside the ten seconds `docker
  stop` allows before escalating to `SIGKILL`.
- A container started **without a TTY** skips the interactive console and waits for
  `SIGINT`/`SIGTERM` instead (see [Configuration](configuration.md#the-owner-console)).
