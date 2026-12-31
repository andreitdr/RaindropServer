# RaindropServer

The self-hosted backend for **Raindrop**, a decentralised chat platform. Every server is an independent instance run
by its owner, with its own users, channels and database. There is no central directory and no federation, and nothing
in the code may assume another server exists.

It is ASP.NET Core (Kestrel) hosted in-process by a console app, targeting `net10.0`. It serves HTTPS only, with a
self-signed certificate by default that clients trust on first use and pin by fingerprint. Data goes in SQLite,
PostgreSQL or SQL Server, each a separately loaded driver assembly. Messages, files and call media are end-to-end
encrypted: the server stores and relays bytes it cannot read.

## The four Raindrop projects

They are checked out side by side in one folder:

| Project | What it is |
|---|---|
| **RaindropServer** (this repo) | The backend: accounts, roles, channels, messages, attachments, voice, push events, notifications and the MLS delivery service |
| [RaindropClient](../RaindropClient/README.md) | The app for macOS, Windows, Linux, iOS and Android, in Rust with native UIs, which compiles RaindropCrypto into itself |
| [RaindropCrypto](../RaindropCrypto/README.md) | The end-to-end encryption core: Rust, MLS (RFC 9420) over OpenMLS. It runs on clients only. This server never links it and never holds a private key |
| [RaindropProto](../RaindropProto/README.md) | The gRPC services and protobuf messages the client and server share. The server compiles them on every build |

The server and the crypto core share byte formats, never code: see the
[wire contracts](../RaindropCrypto/docs/wire-contracts.md) and [the server's side of them](docs/e2ee.md).
RaindropClient is this server's only client, so each is the other's only compatibility reference.

[Notifications](docs/notifications.md) (unread state, mutes, and phone pushes through the owner's own
[push gateway](docs/push-gateway.md)) are off unless the owner turns them on.

## Quick start

You need the .NET 10 SDK, and RaindropProto checked out next to this repository. The build stops with an error when it
is missing.

```bash
dotnet run --project ServerCli
```

The server starts on `https://localhost:5001` with SQLite and a generated self-signed certificate, and drops you into
the owner console, where `help` lists the commands. The first UUID to register owns the server. Voice is off: the
shipped configuration holds no LiveKit key or secret. The Docker stack below switches it on.

To run the tests:

```bash
dotnet test
```

To run the whole stack in Docker, with Postgres and a LiveKit media server for voice:

```bash
cp .env.example .env   # then set POSTGRES_PASSWORD and LIVEKIT_API_SECRET
docker compose up -d server
```

[Local development & Docker](docs/local-development-and-docker.md) covers other databases, the dashboard and building
the image. [Deployment](docs/deployment.md) puts the server on another machine with `deploy.sh`.

## Documentation

The [documentation index](docs/README.md) lists every page by topic. New to the code? Read the
[Architecture overview](docs/architecture-overview.md). The settings in `raindrop.json` are in
[Configuration](docs/configuration.md), what is and is not built is in the [Roadmap](docs/roadmap.md), and the GitHub
Actions workflows are in [CI & releases](docs/ci-and-releases.md).

A change to a feature updates its page in the same commit, and the other project's docs too if it crosses a project
boundary. See [Keeping these docs current](docs/README.md#keeping-these-docs-current).
