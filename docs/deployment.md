# Deploying to a server

[`deploy.sh`](../deploy.sh) puts the server on a Linux machine you reach over SSH, and checks that it came back
as the same server. It deploys a git ref of this repository and one of the sibling
[RaindropProto](../../RaindropProto/README.md) (the wire protocol the server compiles), in one of two modes:

- **docker** (the default) builds the image on that machine with the same `docker-compose.yml` you
  [use locally](local-development-and-docker.md) and restarts the `server` service.
- **bare** (bare metal) builds on your machine and installs the server, PostgreSQL and LiveKit as the machine's
  own services. See [Bare metal](#bare-metal).

Most of this page is about docker mode.

## Contents

- [Running `deploy.sh`](#running-deploysh)
  - [Where it deploys to](#where-it-deploys-to)
- [Bare metal](#bare-metal)
- [What a deploy does](#what-a-deploy-does)
  - [The identity check](#the-identity-check)
  - [What is refused](#what-is-refused)
- [Layout on the server](#layout-on-the-server)
- [First deploy](#first-deploy)
  - [Docker and SSH](#docker-and-ssh)
  - [The generated `.env`](#the-generated-env)
  - [Ports to open](#ports-to-open)
  - [The first build](#the-first-build)
  - [The server setup: notifications](#the-server-setup-notifications)
- [Rolling back](#rolling-back)
- [Backups](#backups)
- [Troubleshooting](#troubleshooting)

## Running `deploy.sh`

```bash
./deploy.sh test             # deploy HEAD to the test server, after showing the plan and asking
./deploy.sh prod             # the same to the production server
./deploy.sh                  # the only server set up; with both set up, one has to be named
./deploy.sh test --mode bare # install without Docker (remembered for that target)
./deploy.sh --ref v1.0.2     # any tag, branch or commit; deploying an older one is the rollback
./deploy.sh --dry-run        # check the server and print the plan, change nothing
./deploy.sh --yes            # no confirmation prompt
./deploy.sh --proto-ref v2   # build against another RaindropProto commit than its HEAD
./deploy.sh --setup          # ask the server's setup questions again (notifications)
```

### Where it deploys to

No server is built in. There are two targets, `test` and `prod`, meant for a server to try builds on and the one
people use. The first run of each asks for the server's address, the SSH user, the directory and the mode. It
remembers the answers in `deploy.local.env` beside the script (`TEST_*` and `PROD_*`), which git ignores.
`push-setup.sh` reads the production server's. Lines written by earlier versions (`DEPLOY_*`) count as
production.

The flags `--host`, `--user`, `--dir` and `--mode`, and the environment variables `DEPLOY_HOST`, `DEPLOY_USER`,
`DEPLOY_DIR` and `DEPLOY_MODE`, override what it remembers. `--host` may be a name from `~/.ssh/config`. The directory is
`raindrop` in that user's home unless told otherwise.

RaindropProto is read from `../RaindropProto`, or from where `--proto-dir` or `DEPLOY_PROTO_DIR` points, at its
`HEAD` unless `--proto-ref` says otherwise.

The examples below write `<user>@<host>` for the target you gave.

## Bare metal

In bare mode [`deploy-bare-metal.sh`](../deploy-bare-metal.sh) does the server's part. Your machine needs the
.NET SDK: the server is published there, self-contained, for the server's processor and C library, so the server
needs no .NET. The server needs systemd or OpenRC, and one of `apt`, `dnf`, `yum`, `zypper`, `pacman` or `apk`
(on Alpine, install `bash` first). The script detects these. The `dnf`, `yum`, `zypper`, `pacman`, `apk` and
OpenRC paths have not been tried on a real machine yet.

Installing needs root. When `sudo` wants a password, `deploy.sh` asks for it on your terminal. Without a
terminal it uploads the build and prints the one command that finishes the deploy.

A deploy installs what is missing (PostgreSQL, the libraries .NET needs, the LiveKit release that
`docker-compose.yml` pins, checked against its checksum), generates the passwords, runs `ServerCli check` with
the new build, and swaps it in. If the server then does not answer, or answers with another identity key, the
previous build is put back. A build that changed the database schema cannot be undone that way, because an older
server refuses a newer database.

| Path | What it is |
|---|---|
| `/opt/raindrop`, `/opt/raindrop.previous` | The server and the build before it |
| `/var/lib/raindrop` | Identity key, TLS certificate, attachments, dashboard account. Never removed |
| `/etc/raindrop` | `server.env` and `livekit.env` (secrets), `livekit.yaml`, `public.env` |

Back up `/var/lib/raindrop`, `/etc/raindrop` and the `raindrop` database. Settings you add to `server.env` are
kept. Logs are in `journalctl -u raindrop` (OpenRC: `/var/log/raindrop.log`). The service has no console, so
use the [dashboard](dashboard.md) to manage the server.

A firewall that is already on (`ufw` or `firewalld`) gets Raindrop's ports opened; none is turned on. With
`ufw`, the dashboard's port is opened to the local network only. The push gateway is not installed in this mode.

A Docker install is not converted: bare mode refuses a deploy directory holding one, and docker mode refuses a
bare-metal server.

## What a deploy does

1. Exports the ref, and the RaindropProto ref, with `git archive`. Only committed files travel, so no `.env`,
   `data/` or build output can leak in, and what runs can always be traced to a pair of commits. Uncommitted
   changes in either repository are not deployed; the script warns when there are some.
2. Checks the server without changing it: Docker usable without `sudo`, Compose v2 present, disk space (a
   warning under 3 GB), what is deployed now, and whether it answers.
3. [Refuses a configuration that would do harm](#what-is-refused), before the running server or its files are
   replaced.
4. Builds the image on the server. A Mac and the server may not share a CPU architecture, and building where
   the image runs avoids emulation and needs no registry. The running server keeps serving until the build has
   succeeded.
5. Checks the configuration with the new image: `docker compose run --rm --no-deps -T server check`, with the
   server's `.env`. `ServerCli check` validates `raindrop.json` and the `RAINDROP_*` variables and runs every
   startup check (the media server, the attachments folder, the dashboard, the push gateway). It does not start
   the server, open a port, or touch the database or the certificate
   ([Configuration](configuration.md#checking-without-starting)). If it fails, the deploy stops there and the
   running server is left alone. When LiveKit's key or secret has changed, this check does not ask LiveKit,
   which still holds the old pair until step 6; the new server asks it as it starts.
6. Restarts with `docker compose up -d server`, which also keeps `postgres` and `livekit` up as the compose
   file describes. A service whose configuration did not change is not recreated, so of these only the server
   restarts, and `livekit` too when its key pair changed. Where `data/push/gateway.env` exists, the deploy also
   builds and starts the
   [push gateway](push-gateway.md#beside-the-server-on-the-owners-own-docker-host).
7. Waits up to 120 s for the new server to answer its handshake. Over SSH it runs `ServerCli probe` inside the
   container: a gRPC `GetServerInfo` call that prints the protocol version, fingerprint and identity key as
   `key=value` lines. This way your machine needs only `git`, `ssh` and `sed` (and `curl`, to check a push
   gateway from here). It gives up early once the container has kept restarting for 20 s, and prints the server's
   log if it never comes up. A restart or two on a first start is normal: the server exits when it cannot reach
   its database and leaves the retrying to Docker.
8. Compares the identity key with the one from before, and records the release.

The plan shows a `notify` line, with what the setup chose for notifications, and a `checked by` line for the
configuration check in step 5.

### The identity check

Clients pin the server's identity key
([Transport security](transport-security.md#the-server-identity-key-changing-the-certificate-without-breaking-pins)).
A different key after a deploy means `data/server` was empty or not mounted, so the deploy is reported as
failed and is not recorded. A replaced certificate with the same key is only a warning.

The first deploy after the move to gRPC replaces a server that has no `probe` command. The image marks that it
has one (`SERVERCLI_HAS_PROBE`), so the script does not run it in an older container. It cannot learn the old
key then, and warns that it skips the check this once. Compare the `Server identity` line in the log by hand
afterwards.

### What is refused

Problems are reported together where they can be, and the running server and its source are untouched when a
deploy is refused. The server's `.env` may already have been created, or had
[missing secrets](#the-generated-env) or the [setup's answers](#the-server-setup-notifications) written to it.

- `RAINDROP_DEV_WIPE_DATABASE` is on in the server's `.env`. It would
  [drop every table on each start](local-development-and-docker.md#wiping-the-database-on-every-start).
- `POSTGRES_PASSWORD` is still the `.env.example` placeholder and `data/postgres` was created with it. Before the
  database exists, the deploy generates a password instead.
- Docker Compose rejects the configuration, for example because a required variable is missing from `.env`.
  (`docker compose config` runs against the new compose file and the server's `.env`.)
- `.env` is missing but `data/postgres` exists. The database's password came from the `.env` that is gone, and a
  newly generated one would lock the server out of its own data.
- A `docker-compose.override.yml` that `deploy.sh` did not write is in the way.

## Layout on the server

| Path (under the deploy directory) | What it is | A deploy |
|---|---|---|
| `.env` | Passwords and settings, mode 600 | Creates it once and never copies it off the machine. Afterwards it writes the two notification settings, and [generates](#the-generated-env) a secret that is missing, too short or published |
| `data/` | The database, the TLS certificate and identity key, the encrypted attachments | Never deletes or replaces anything in it; only corrects the owner of files in `data/server` |
| `src/` | The exported source; the Docker build context | Replaces it whole |
| `proto/` | The exported RaindropProto; the build's second context (`raindrop_proto`) | Replaces it whole |
| `docker-compose.yml`, `livekit.yaml` | Copied from the export | Replaces them |
| `docker-compose.override.yml` | Written by the script; points the build at `src/` and `proto/` | Rewrites it |
| `.deployed`, `deploy.log` | The last release that came up healthy (server and protocol commits), and the history of them | Updates them only after a healthy deploy |

`src/` is kept apart from the directory that holds `data/` on purpose. On Linux, Postgres's data directory is
unreadable to ordinary users, and a `docker build` whose context contains it fails with *permission denied*.
Docker Desktop hides this, which is why it does not show up locally.

Run `docker compose` commands by hand from the deploy directory (`cd raindrop && docker compose logs -f server`).

## First deploy

The first run asks [where to deploy](#where-it-deploys-to) and then, once the server is reachable, goes through
the [server setup](#the-server-setup-notifications).

### Docker and SSH

The server needs Docker with the Compose v2 plugin, and a user that may run `docker` without `sudo`
(`sudo usermod -aG docker <user>`, then log in again). Install an SSH key so the script does not ask for a
password. Without one it asks once per run. Host keys are always verified.

```bash
ssh-keygen -t ed25519            # if you have no key yet
ssh-copy-id <user>@<host>
```

### The generated `.env`

With no `.env` in the deploy directory, the first deploy creates one, and the plan says so before you confirm.
It holds:

- Generated passwords, read from `/dev/urandom`, so the server needs no `openssl`. None is printed.
- `RAINDROP_DEV_WIPE_DATABASE=false`.
- `LIVEKIT_NODE_IP=127.0.0.1`. The signalling relay replaces it with the address each client reached the server
  by, so calls work from the LAN and from outside it ([Voice](voice.md#finding-livekits-address)). Any other
  address is given to every client as it is.
- Postgres bound to `127.0.0.1` rather than published to the network, since only the server container talks to
  it.

Nothing in it has to be written by hand. A `.env` that is already there is kept, whoever wrote it, and the
deploy generates only what the server could not safely run on, naming each one in the plan before you confirm:

- `LIVEKIT_API_SECRET` that is missing, shorter than 32 characters, or the one that releases up to 26.12.0
  Beta 2 shipped in `raindrop.json`
- `LIVEKIT_NODE_IP` that is one of the server's own addresses, which earlier versions of `deploy.sh` wrote. It goes
  back to `127.0.0.1`, because clients on other networks cannot reach a LAN address
- `MSSQL_SA_PASSWORD` that is missing (Compose asks for it even though SQL Server is not started)
- `POSTGRES_PASSWORD` that is missing or still the placeholder, but only before `data/postgres` exists, because
  the database keeps the password it was made with

Back `.env` up with `data/`: `data/postgres` is initialised with that password.

### Ports to open

If the server has a firewall, open these to the clients:

| Port | For |
|---|---|
| `5001/tcp` | The API, the event stream and the voice signalling relay |
| `7881/tcp`, `7882/udp` | LiveKit's media |

Do not open `5002/tcp` to the internet. It is the [owner dashboard](dashboard.md), which answers only private
networks and is for you alone. Set `RAINDROP_DASHBOARD_PUBLISH` in the server's `.env` to publish it on one LAN
address, or to `127.0.0.1:5002` and reach it with `ssh -L 5002:127.0.0.1:5002 <server>`.

A first deploy lists these ports when it finishes. Until the dashboard is set up, a deploy also prints its
address and one-time setup code, which `docker compose logs server` shows too.

### The first build

The first build pulls about 1 GB of base images; later ones reuse the layer cache. The server generates its
certificate and identity key when it first starts, and a client that connects after that pins them.

The image runs as a non-root user, and Docker creates a missing `data/server` owned by root. On Linux that
leaves the server unable to write its certificate and key. The deploy fixes the owner from inside a throwaway
container, which needs no `sudo`, and touches only entries with the wrong owner.

### The server setup: notifications

Notifications (unread dots, mark as read, mute, and telling members about new messages) are the owner's choice
and [off by default](notifications.md#the-owners-switch). The deploy asks about them:

- on a first deploy
- on the first deploy after this question was added (the server's `.env` has no `RAINDROP_NOTIFICATIONS_ENABLED`)
- whenever you pass `--setup`

It explains what a server that keeps them stores, and that a notification says who wrote in which channel and
never what. It links to the details, then asks whether to turn them on. The default is no.

If you say yes, it explains phone pushes and push gateways step by step, with links (Firebase, Apple's APNs,
nginx proxy manager or Caddy for the reverse proxy, Let's Encrypt, a note on Cloudflare). It then asks for your
own gateway's URL; leave it empty for no phone pushes. It checks the format, asks `<url>v1/health` from the
deploying machine and shows the answer. If the gateway cannot be reached you can re-enter the URL, keep it
anyway or choose none. If something answers that is not a working gateway, you can re-enter the URL or choose
none. A Cloudflare 521 or 522 is explained: Cloudflare could not reach your origin.
[`push-setup.sh`](push-gateway.md#beside-the-server-on-the-owners-own-docker-host) sets the gateway up.

For scripts, the flags answer without asking:

```bash
./deploy.sh --notifications on --push-url https://push.example.org/
./deploy.sh --notifications off
./deploy.sh --push-url none
```

`--push-url` with an address turns notifications on, and the deploy stops if no working gateway answers there.
Without a terminal, or with `--yes`, a server that was never asked stays off.

The answers are written to the server's `.env` as `RAINDROP_NOTIFICATIONS_ENABLED` and
`RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL`, and every later deploy keeps them. An older
`RAINDROP_PUSH_GATEWAY_URL` is moved to the new name and removed. `docker-compose.yml` passes
`RAINDROP_NOTIFICATIONS_ENABLED` to the server (`false` when unset). The override the deploy writes passes the
URL, and only when one is set.

## Rolling back

`.deployed` names the last release that came up healthy, and a failed deploy prints the command:

```bash
./deploy.sh --ref <that commit>
```

This works like any other deploy, and the layer cache makes it quick. It runs older code against the current
database, and nothing undoes the [schema migrations](database-modules.md#schema-migrations) a newer build
applied. A build that has the migration runner refuses to start on a database a newer build has migrated, so
going back past a migration needs a database dump taken before the upgrade. Take one before deploying a release
that changes what is stored.

## Backups

Back up three things together:

- `.env`
- `data/server`, which holds the identity key, the certificate and the attachments. Losing the key locks out
  every client that pinned it.
- the database

Copy Postgres with a dump rather than its live directory:

```bash
ssh <user>@<host> 'cd raindrop && docker compose exec -T postgres sh -c '"'"'pg_dump -U "$POSTGRES_USER" "$POSTGRES_DB"'"'"'' > raindrop.sql
```

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `Host key verification failed` | First connection from this machine. Run `ssh <user>@<host>` once, check the fingerprint, accept it. |
| `docker is not usable … permission denied` | The user is not in the `docker` group; see [Docker and SSH](#docker-and-ssh). |
| The build is killed or very slow | The server is short on memory. Add swap, or free some, and deploy again. The layer cache keeps the finished steps. |
| `port is already allocated` | Something else on the server uses 5001, 7881 or 7882. For the first, set `RAINDROP_PORT` in the server's `.env`; the LiveKit ports are fixed in `docker-compose.yml`. |
| The deploy stops at *checking the configuration* | `ServerCli check` found an error. Its report names the setting and what to do. Fix `raindrop.json` or the server's `.env` and deploy again. The running server was not touched. An unreachable push gateway is only a warning. |
| The gateway answers 522 in the setup | Cloudflare reached no origin. Check the DNS record, that the reverse proxy forwards to port 5003 of the host, and that the `pushgateway` service runs. |
| A phone gets no pushes, the app is closed | Notifications are off, there is no gateway URL, or the gateway lacks that platform's credentials. `docker compose logs server` shows the `Notifications:` line and the check's warnings; `./deploy.sh --setup` changes the answers. |
| The new server does not come up | The script prints its log; the [startup validation report](configuration.md#startup-validation) names what is wrong. |
| Two deploys at once | The second stops with *another deploy is already running* (where `flock` exists). |
| The connection dropped mid-deploy | Run it again; every step is safe to repeat. |
