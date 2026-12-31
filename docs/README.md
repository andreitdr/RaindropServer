# RaindropServer documentation

RaindropServer is the self-hosted backend for Raindrop, a decentralised chat platform. Every server is an
independent instance run by its owner, with its own users, channels and database. There is no central
directory, and nothing assumes another server exists.

These pages describe the server as it is today, one area per page. If you are new to the code, start with the
[Architecture overview](architecture-overview.md). The [Roadmap](roadmap.md) says what is and is not built.

## The four Raindrop projects

Raindrop is four repositories, checked out side by side in one folder:

| Project | What it is | Its docs |
|---|---|---|
| **RaindropServer** (this one) | The self-hosted backend: ASP.NET Core, one instance per server, run by its owner | You are here |
| [RaindropClient](../../RaindropClient/README.md) | The app for macOS, Windows, Linux, iOS and Android, in Rust with native UIs. It compiles RaindropCrypto into itself | [Client docs](../../RaindropClient/docs/README.md) |
| [RaindropCrypto](../../RaindropCrypto/README.md) | The end-to-end encryption core: Rust, MLS (RFC 9420) over OpenMLS. It runs only on clients. This server never links it and never holds a private key | [Crypto docs](../../RaindropCrypto/docs/README.md) |
| [RaindropProto](../../RaindropProto/README.md) | The wire protocol: every gRPC service and protobuf message a client and a server exchange. This server compiles it on every build | [Proto docs](../../RaindropProto/docs/README.md) |

The server's part in encryption is to carry bytes it cannot read. It stores ciphertext, runs the MLS delivery
service and relays pairing blobs. The formats it has to agree on with the core are in
[RaindropCrypto's wire contracts](../../RaindropCrypto/docs/wire-contracts.md), and the server's side of them is
in [End-to-end encryption](e2ee.md).

## Contents

### Getting started

- [Architecture overview](architecture-overview.md): the eleven projects of the solution, how they depend on
  each other, and what happens at startup and shutdown.
  - [Solution layout](architecture-overview.md#solution-layout)
  - [Running the server](architecture-overview.md#running-the-server)
- [Local development & Docker](local-development-and-docker.md): running the server from source, or the whole
  stack with a database and LiveKit in Docker Compose.
  - [Running the CLI directly](local-development-and-docker.md#running-the-cli-directly)
  - [Tests](local-development-and-docker.md#tests)
  - [Running the whole stack with Docker Compose](local-development-and-docker.md#running-the-whole-stack-with-docker-compose)
  - [Local databases via Docker](local-development-and-docker.md#local-databases-via-docker)
  - [Building the Docker image](local-development-and-docker.md#building-the-docker-image)
- [Configuration](configuration.md): every setting, what is checked before the server listens, and the owner's
  console.
  - [`raindrop.json` reference](configuration.md#raindropjson-reference)
  - [Environment variable overrides](configuration.md#environment-variable-overrides)
  - [Startup validation](configuration.md#startup-validation)
  - [The owner console](configuration.md#the-owner-console)

### Running a server

- [Deploying to a server](deployment.md): putting the server on a Docker host over SSH with `deploy.sh`.
  - [What a deploy does](deployment.md#what-a-deploy-does), and [what is refused](deployment.md#what-is-refused)
  - [Layout on the server](deployment.md#layout-on-the-server)
  - [First deploy](deployment.md#first-deploy)
  - [Rolling back](deployment.md#rolling-back)
  - [Backups](deployment.md#backups)
- [Owner dashboard](dashboard.md): the owner's web page on a port of its own, with status, resource use and
  account tools.
  - [Who can reach it](dashboard.md#who-can-reach-it)
  - [Signing in](dashboard.md#signing-in)
  - [Reported messages](dashboard.md#reported-messages)
  - [Recovering an account](dashboard.md#recovering-an-account)
- [Push gateway](push-gateway.md): `PushGateway`, the small service on the owner's own domain that forwards a server's
  pushes to APNs and FCM.
  - [Why it exists](push-gateway.md#why-it-exists)
  - [HTTP API](push-gateway.md#http-api)
  - [Rate limits](push-gateway.md#rate-limits)
  - [Configuration](push-gateway.md#configuration)
  - [Running it](push-gateway.md#running-it)
- [CI & releases](ci-and-releases.md): the GitHub Actions workflows that build and test `main` and `internal`, and
  package a release or beta tag.
  - [`ci.yml`](ci-and-releases.md#ciyml-build-and-test)
  - [`release.yml`](ci-and-releases.md#releaseyml-package-and-publish)
  - [Betas](ci-and-releases.md#betas)

### Accounts and access

- [Users](users.md): how an account is created, signed in to, left and erased.
  - [Lifecycle](users.md#lifecycle)
  - [Signing in with a device key](users.md#signing-in-with-a-device-key), which also registers
  - [User API](users.md#user-api)
- [Members](members.md): the roster, presence, removing and inviting people, and member profiles.
  - [Presence](members.md#presence-is-derived-never-stored)
  - [Kick and ban](members.md#removing-members-kick-and-ban)
  - [Invites](members.md#invites)
  - [Profiles](members.md#profiles)
  - [Member API](members.md#member-api)
- [Roles & permissions](roles-and-permissions.md): what members may do on a server, and who decides it.
  - [The list of permissions](roles-and-permissions.md#the-list)
  - [Storage](roles-and-permissions.md#storage), by name
  - [The two built-in roles](roles-and-permissions.md#the-two-built-in-roles)
  - [Who may change what](roles-and-permissions.md#who-may-change-what)
  - [Role API](roles-and-permissions.md#role-api)

### Features

- [Channels](channels.md): what every channel has in common, and the direct channels between two members.
  - [`IChannelModule`](channels.md#ichannelmodule)
  - [Order, categories and topics](channels.md#order-categories-and-topics)
  - [Direct messages](channels.md#direct-messages)
  - [Permissions](channels.md#permissions)
  - [Channel API](channels.md#channel-api)
- [Messages](messages.md): how text messages are sent, stored, paged, changed, reported and deleted.
  - [Reporting an encrypted message](messages.md#reporting-an-encrypted-message)
  - [Edits, reactions and replies](messages.md#edits-reactions-and-replies)
  - [Pinned messages](messages.md#pinned-messages)
  - [Disappearing messages](messages.md#disappearing-messages)
  - [Deletion](messages.md#deletion-is-a-tombstone)
  - [History paging](messages.md#history-paging)
  - [Message API](messages.md#message-api)
- [Attachments](attachments.md): encrypted files in messages, with streamed, resumable uploads.
  - [What the server can enforce](attachments.md#what-the-server-can-enforce) of the owner's size and type rules
  - [Lifecycle](attachments.md#lifecycle), from upload to cleanup
  - [Storage](attachments.md#storage)
  - [Attachment API](attachments.md#attachment-api)
- [Voice channels](voice.md): group calls on a LiveKit sidecar, with mute, deafen, camera video and screen sharing.
  - [Permissions](voice.md#permissions), including muting a member for everyone
  - [Camera video](voice.md#camera-video)
  - [Screen sharing](voice.md#screen-sharing)
  - [The signalling relay](voice.md#the-signalling-relay)
  - [End-to-end encrypted calls](voice.md#end-to-end-encrypted-calls)
  - [Voice API](voice.md#voice-api)
  - [Running LiveKit](voice.md#running-livekit)
- [Notifications](notifications.md): unread state and mutes kept per account and synced to its devices, and
  encrypted pushes to phones with no open stream.
  - [The owner's switch](notifications.md#the-owners-switch)
  - [Read markers](notifications.md#read-markers)
  - [Mutes](notifications.md#mutes)
  - [Phone pushes](notifications.md#phone-pushes)

### Security

- [Transport security](transport-security.md): TLS, self-signed certificates, and the fingerprint and identity key
  clients pin.
  - [TLS everywhere](transport-security.md#tls-everywhere)
  - [Certificates and pinning](transport-security.md#certificates-and-pinning)
  - [What TLS does not cover](transport-security.md#what-tls-does-not-cover)
- [End-to-end encryption](e2ee.md): the server's side of identities, devices, session binding and the MLS delivery
  service.
  - [What is encrypted](e2ee.md#what-is-encrypted), and [what stays visible](e2ee.md#what-stays-visible-to-the-server)
  - [Identity vault, authenticator and pairing](e2ee.md#identity-vault-authenticator-and-pairing)
  - [Getting back into an account](e2ee.md#getting-back-into-an-account)
  - [Replacing the identity](e2ee.md#replacing-the-identity)
  - [The delivery service](e2ee.md#the-delivery-service): groups, commits, key packages and Welcomes
  - [Recovering a broken group](e2ee.md#recovering-a-broken-group)

### Protocol and internals

- [gRPC services & DI wiring](grpc-services.md): the `raindrop.v1` services, how a call is authenticated, refused and
  limited, and the methods that register it all.
  - [The services](grpc-services.md#the-services)
  - [Authentication](grpc-services.md#authentication)
  - [Errors](grpc-services.md#errors)
  - [Rate limits](grpc-services.md#rate-limits)
  - [`IRouteContributor`](grpc-services.md#iroutecontributor)
  - [DI registration surface](grpc-services.md#di-registration-surface), with `AddRaindropServer` and
    `AddRaindropGrpc`
- [Wire format](wire-formats.md): protobuf over gRPC, and the [three things that are
  not](wire-formats.md#what-is-not-protobuf-and-why).
- [Events (push)](events.md): the bidirectional `EventService.Connect` stream that tells clients about changes.
  - [Connecting](events.md#connecting)
  - [Every event](events.md#events)
  - [How a stream ends](events.md#how-a-stream-ends)
  - [Heartbeats, sessions and presence](events.md#heartbeats-sessions-and-presence)
  - [Architecture, and the seams for plugins](events.md#architecture-and-the-seams-for-plugins)
- [Database modules](database-modules.md): the `IDatabaseDriver` contract, the relational stores the shipped drivers
  share, and the schema.
  - [Adding a driver](database-modules.md#adding-a-driver)
  - [Schema](database-modules.md#schema)
  - [Schema migrations](database-modules.md#schema-migrations)

### Status

- [Roadmap](roadmap.md): what the server does today, what is missing, and what will not be built.
  - [Implemented](roadmap.md#implemented)
  - [Not implemented yet](roadmap.md#not-implemented-yet)
  - [Deliberately not planned](roadmap.md#deliberately-not-planned)

## Quick facts

- **Stack:** ASP.NET Core (Kestrel) hosted in-process by a plain console app, targeting `net10.0`.
- **Databases:** SQLite (default), PostgreSQL and SQL Server. Each is a separate assembly, loaded independently.
- **Transport:** TLS always. The certificate is self-signed by default, and clients trust it on first use and pin its
  fingerprint, as SSH does with host keys.
- **API:** gRPC and protobuf only, defined in [RaindropProto](../../RaindropProto/README.md), with no REST and no
  JSON for clients. The one route clients use that is not gRPC is the voice signalling relay, which carries
  LiveKit's own protocol. The [owner dashboard](dashboard.md) uses JSON on its own port, which clients never use.
- **Push:** a bidirectional gRPC stream delivers every change a member may see, as it happens, and presence comes
  from its heartbeats. While the owner has notifications on, phones with no stream get an encrypted push through a
  [push gateway](push-gateway.md).
- **Encryption:** text messages, files and call media are end-to-end encrypted. The server holds identity and
  device records, the sealed root and vault, group state and ciphertext. It never holds a private key, and it sees
  the text of a new message only if the owner allows plaintext messages (off by default) or a member reports one. The
  client drives each channel's MLS group through the delivery service; see
  [RaindropClient's messages page](../../RaindropClient/docs/messages-chat.md#encryption).
- **Capabilities:** a server names its optional features, such as `e2ee.devices.v1`, `e2ee.delivery.v1`,
  `e2ee.voice.v1` and `identity.replacement.v1`, so a client can tell what it supports. The
  [full list](../../RaindropProto/docs/conventions.md#capabilities) is in RaindropProto.
- **Implemented:**
  - accounts, sessions, roles and permissions, kicks, bans, invites and member profiles
  - text channels, direct messages, edits, reactions, replies, pins, disappearing messages, reports and encrypted
    files
  - voice channels on a LiveKit sidecar, with camera video and screen sharing
  - push events, unread state, mutes and phone pushes
  - the server's side of end-to-end encryption: identities and their replacement, the vault, the pairing relay and
    the MLS delivery service
- **Not implemented yet:** threads, per-channel permission overrides, and event replay or resume (a client that
  reconnects reads its state again). The [Roadmap](roadmap.md#not-implemented-yet) has the full list and the seams
  each would go through.

## Keeping these docs current

Update the page in the same change as the feature: a new RPC, a changed contract, a new permission, a new database
driver, a new config option. Docs that no longer match the code mislead people, which is worse than having none. If a
change fits no page, add one and link it from [Contents](#contents).

- **Roadmap.** When something moves between implemented and not, move it in the [Roadmap](roadmap.md) in the same
  change. A gap that crosses a project boundary also goes in the other project's roadmap
  ([RaindropCrypto](../../RaindropCrypto/docs/roadmap.md), [RaindropClient](../../RaindropClient/docs/roadmap.md)).
- **The API.** A change to what the client and server say is a change to
  [RaindropProto](../../RaindropProto/docs/README.md) first. Update the matching
  [RaindropClient page](../../RaindropClient/docs/README.md) too.
- **Crypto formats.** If a change touches a crypto byte format, also update
  [RaindropCrypto's wire contracts](../../RaindropCrypto/docs/wire-contracts.md).
