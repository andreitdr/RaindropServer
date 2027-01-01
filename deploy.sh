#!/usr/bin/env bash
# Deploys RaindropServer over SSH and checks that the server came back as the same server. Two ways:
#   docker   exports a git ref, builds the image on the server with docker compose, restarts the stack
#   bare     builds here, installs Raindrop, PostgreSQL and LiveKit as the server's own services
#            (deploy-bare-metal.sh, which detects the Linux distribution and its package manager)
#
# Usage:
#   ./deploy.sh test            # deploy HEAD (what is committed) to the test server, after asking
#   ./deploy.sh prod            # the same to the production server
#   ./deploy.sh                 # the only server set up; with both set up, one has to be named
#   ./deploy.sh --ref v1.0.2    # deploy any tag, branch or commit; deploying an older one is the rollback
#   ./deploy.sh --dry-run       # check the server and show the plan, change nothing
#   ./deploy.sh --yes           # skip the confirmation
#   ./deploy.sh --setup         # go through the server's setup questions again (notifications)
#
# Where to (flags, or the environment variables in brackets). Nothing is assumed: the first run of a
# target (test or prod) asks, and remembers the answers in deploy.local.env beside this script
# (git-ignored), as TEST_* and PROD_*. push-setup.sh reads the PROD_* ones.
#   --mode docker|bare how it is installed there; a bare-metal deploy needs the .NET SDK here
#                                                      [DEPLOY_MODE, default docker]
#   --host <address>   the server's address or an ~/.ssh/config name       [DEPLOY_HOST]
#   --user <name>      the SSH user, who must be allowed to run docker     [DEPLOY_USER]
#   --dir <path>       the deploy directory there; relative paths start in that user's home
#                                                      [DEPLOY_DIR, default raindrop]
#
# The server's setup. Asked on the first deploy, and on the first one after a release adds a question;
# remembered in the server's .env afterwards and kept by every later deploy. --setup asks again. The
# flags answer without asking (for scripts and --yes):
#   --notifications on|off    unread state, mute and notifications; off unless turned on
#   --push-url <https url>    the owner's own push gateway for phones; "none" for no phone pushes
#
# The wire protocol the server compiles comes from the sibling RaindropProto checkout:
#   --proto-ref <ref>  the RaindropProto commit to build against        [default HEAD]
#   --proto-dir <path> where that checkout is   [DEPLOY_PROTO_DIR, default ../RaindropProto]
#
# How it works:
#   1. `git archive` exports the ref, and the RaindropProto ref beside it. Only committed files travel,
#      so no .env, data/ or build output can leak in, and what runs on the server is always traceable
#      to a pair of commits.
#   2. The image is built ON the server by docker compose. A Mac and the server may not share a CPU
#      architecture, and building where the image runs sidesteps emulation and needs no registry. The
#      running server keeps serving until the build has succeeded.
#   3. `docker compose up -d server` swaps the container (which also keeps postgres and livekit up, as
#      docker-compose.yml describes). Nothing is recreated that did not change.
#   4. The new server is asked for its handshake (`ServerCli probe`, a gRPC GetServerInfo call made
#      inside its container) until it answers, and its identity key is compared with the one it had
#      before: clients pin that key, and a different one means data/server was lost or not mounted.
#
# On the server, under the deploy directory:
#   .env        passwords and settings, never copied off the machine. Created on the first deploy with
#               generated secrets; nothing in it has to be written by hand. A later deploy keeps what is
#               there, and generates only a secret that is missing, too short or was published.
#   data/       everything that must outlive a deploy: the database, the TLS certificate, the identity key
#               and the encrypted attachments. A deploy never lists, moves or deletes anything in it.
#   src/        the exported source and the docker build context, replaced wholesale on every deploy.
#               It has to be separate from data/: on Linux Postgres's data directory is unreadable to
#               ordinary users, which fails a `docker build` whose context contains it.
#   proto/      the exported RaindropProto, the build's second context (raindrop_proto); replaced too.
#   docker-compose.yml, livekit.yaml    copied from the export
#   docker-compose.override.yml         written by this script; points the build at src/ and proto/
#
# Refused before anything is touched: a server .env that turns on RAINDROP_DEV_WIPE_DATABASE (it would
# drop every table on each start), a database created with the .env.example password, a compose
# configuration Docker rejects, and a missing .env next to an existing database (a new password would
# lock the server out of it). Every problem found is reported together.

set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Where to deploy: the environment and the flags, then what an earlier run of this target remembered.
# DEPLOY_* lines are what earlier versions wrote; they count as the production server.
LOCAL_SETTINGS="$ROOT_DIR/deploy.local.env"
saved() { if [ -f "$LOCAL_SETTINGS" ]; then sed -n "s/^$1=//p" "$LOCAL_SETTINGS" | tail -n 1; fi; }
TARGET_NAME=""
HOST="${DEPLOY_HOST:-}"
SSH_USER="${DEPLOY_USER:-}"
REMOTE_DIR="${DEPLOY_DIR:-}"
MODE="${DEPLOY_MODE:-}"
REF="HEAD"
DRY_RUN=false
ASSUME_YES=false
SETUP=false
NOTIFICATIONS=""   # on|off from --notifications; empty: keep the server's, or ask
PUSH_URL=""        # from --push-url; "none" for no phone pushes
PROTO_REF="HEAD"
PROTO_DIR="${DEPLOY_PROTO_DIR:-}"
HEALTH_TIMEOUT=120   # seconds to wait for the new server to answer
CRASH_LOOP_GRACE=20  # seconds of restarting tolerated before giving up early

log()  { printf '\n\033[1;34m==>\033[0m \033[1m%s\033[0m\n' "$1"; }
ok()   { printf '\033[1;32m✓\033[0m %s\n' "$1"; }
warn() { printf '\033[1;33m!\033[0m %s\n' "$1" >&2; }
fail() { printf '\033[1;31m✗\033[0m %s\n' "$1" >&2; }
die()  { fail "$1"; exit 1; }

usage() {
    cat <<EOF
Usage: ./deploy.sh [test|prod] [--mode docker|bare] [--ref <tag|branch|commit>] [--dry-run] [--yes] [--host <address>] [--user <name>] [--dir <path>]
                   [--proto-ref <tag|branch|commit>] [--proto-dir <path>]
                   [--setup] [--notifications on|off] [--push-url <https url>|none]

Deploys the committed state of this repository (HEAD unless --ref says otherwise), built against the
committed state of ../RaindropProto (HEAD unless --proto-ref says otherwise), to
the target's server. See the comment at the top of this file for what happens there.
EOF
}

value_of() { [ "$#" -ge 2 ] || die "$1 needs a value"; }

while [ $# -gt 0 ]; do
    case "$1" in
        test|prod) [ -z "$TARGET_NAME" ] || die "name one target, test or prod"; TARGET_NAME="$1"; shift ;;
        --mode)    value_of "$@"; MODE="$2"; shift 2 ;;
        --ref)     value_of "$@"; REF="$2"; shift 2 ;;
        --host)    value_of "$@"; HOST="$2"; shift 2 ;;
        --user)    value_of "$@"; SSH_USER="$2"; shift 2 ;;
        --dir)     value_of "$@"; REMOTE_DIR="$2"; shift 2 ;;
        --proto-ref) value_of "$@"; PROTO_REF="$2"; shift 2 ;;
        --proto-dir) value_of "$@"; PROTO_DIR="$2"; shift 2 ;;
        --dry-run) DRY_RUN=true; shift ;;
        --yes|-y)  ASSUME_YES=true; shift ;;
        --setup)   SETUP=true; shift ;;
        --notifications)
            value_of "$@"
            case "$2" in on|off) NOTIFICATIONS="$2" ;; *) die "--notifications takes on or off" ;; esac
            shift 2 ;;
        --push-url) value_of "$@"; PUSH_URL="$2"; shift 2 ;;
        -h|--help) usage; exit 0 ;;
        *)         die "unknown argument '$1' (try --help)" ;;
    esac
done

# ---- Where to: asked once, remembered ----------------------------------------------------------------

ask() {  # ask <prompt> <default>: one line from the terminal, or the default when the answer is empty
    local answer
    read -r -p "$1${2:+ [$2]}: " answer
    printf '%s' "${answer:-$2}"
}

if [ -z "$TARGET_NAME" ]; then
    HAS_TEST="$(saved TEST_HOST)"
    HAS_PROD="$(saved PROD_HOST)"; HAS_PROD="${HAS_PROD:-$(saved DEPLOY_HOST)}"
    if [ -n "$HAS_TEST" ] && [ -n "$HAS_PROD" ]; then
        die "two servers are set up; say which: ./deploy.sh test ($HAS_TEST) or ./deploy.sh prod ($HAS_PROD)"
    fi
    if [ -n "$HAS_TEST" ]; then TARGET_NAME=test; else TARGET_NAME=prod; fi
fi
PREFIX="$(printf '%s' "$TARGET_NAME" | tr 'a-z' 'A-Z')"
remembered() {
    local value
    value="$(saved "${PREFIX}_$1")"
    if [ -z "$value" ] && [ "$PREFIX" = PROD ]; then value="$(saved "DEPLOY_$1")"; fi
    printf '%s' "$value"
}
HOST="${HOST:-$(remembered HOST)}"
SSH_USER="${SSH_USER:-$(remembered USER)}"
REMOTE_DIR="${REMOTE_DIR:-$(remembered DIR)}"
REMOTE_DIR="${REMOTE_DIR:-raindrop}"
MODE="${MODE:-$(remembered MODE)}"

if [ -z "$HOST" ] || [ -z "$SSH_USER" ]; then
    [ -t 0 ] || die "where to deploy is not known yet: pass --host and --user (or DEPLOY_HOST and DEPLOY_USER) once"
    cat <<'WHERE'

Where should Raindrop run? This is asked once per target and remembered in deploy.local.env.

  The server is any Linux machine reachable over SSH, with a user who should log in with a key rather
  than a password (ssh-copy-id <user>@<host>).
  For a docker install it needs Docker and the Compose plugin, which that user may run without sudo
  (sudo usermod -aG docker <user>, then log in again). For a bare-metal install it needs sudo.
    Docker Engine:   https://docs.docker.com/engine/install/
    Compose plugin:  https://docs.docker.com/compose/install/linux/

WHERE
    [ -n "$HOST" ] || HOST="$(ask "The server's address (an IP, a host name, or an ~/.ssh/config name)" "")"
    [ -n "$SSH_USER" ] || SSH_USER="$(ask "The SSH user on it" "")"
    REMOTE_DIR="$(ask "The folder there to deploy into (relative to that user's home)" "$REMOTE_DIR")"
    [ -n "$MODE" ] || MODE="$(ask "Install with docker, or bare (bare metal)" "docker")"
    { [ -n "$HOST" ] && [ -n "$SSH_USER" ]; } || die "both the address and the user are needed"
fi
MODE="${MODE:-docker}"
case "$MODE" in docker|bare) ;; *) die "--mode takes docker or bare, not '$MODE'" ;; esac

# Everything below ends up inside ssh command lines, so accept only plain values.
REMOTE_DIR="${REMOTE_DIR#\~/}"
[[ "$HOST" =~ ^[A-Za-z0-9._-]+$ ]]              || die "--host '$HOST' is not a plain host name or address"
[[ "$SSH_USER" =~ ^[a-z_][a-z0-9_-]*$ ]]        || die "--user '$SSH_USER' is not a plain user name"
[[ "$REMOTE_DIR" =~ ^/?[A-Za-z0-9._/-]+$ ]]     || die "--dir '$REMOTE_DIR' contains characters other than letters, digits and . _ / -"
[[ "$REMOTE_DIR" != *..* ]]                     || die "--dir '$REMOTE_DIR' must not contain '..'"
[[ "$REF" =~ ^[A-Za-z0-9._/@^~-]+$ ]]           || die "--ref '$REF' is not a plain tag, branch or commit name"
[[ "$PROTO_REF" =~ ^[A-Za-z0-9._/@^~-]+$ ]]     || die "--proto-ref '$PROTO_REF' is not a plain tag, branch or commit name"

TOOLS="git ssh sed"
[ "$MODE" != bare ] || TOOLS="$TOOLS tar dotnet"
for tool in $TOOLS; do
    command -v "$tool" >/dev/null 2>&1 || die "'$tool' is required but was not found on this machine"
done

# Remembered for the next run (and for push-setup.sh) once they are known to be well formed. The other
# target's lines are kept; old DEPLOY_* lines become PROD_*.
remember() {
    local other=TEST kept=""
    [ "$PREFIX" = PROD ] || other=PROD
    if [ -f "$LOCAL_SETTINGS" ]; then
        kept="$(grep "^${other}_" "$LOCAL_SETTINGS" || true)"
        if [ "$other" = PROD ] && [ -z "$kept" ]; then
            kept="$(sed -n -e 's/^DEPLOY_HOST=/PROD_HOST=/p' -e 's/^DEPLOY_USER=/PROD_USER=/p' -e 's/^DEPLOY_DIR=/PROD_DIR=/p' "$LOCAL_SETTINGS")"
        fi
    fi
    {
        echo "# Where deploy.sh and push-setup.sh deploy to. Written by deploy.sh; edit or delete freely."
        [ -z "$kept" ] || printf '%s\n' "$kept"
        printf '%s_HOST=%s\n%s_USER=%s\n%s_DIR=%s\n%s_MODE=%s\n' \
            "$PREFIX" "$HOST" "$PREFIX" "$SSH_USER" "$PREFIX" "$REMOTE_DIR" "$PREFIX" "$MODE"
    } > "$LOCAL_SETTINGS.new"
    mv "$LOCAL_SETTINGS.new" "$LOCAL_SETTINGS"
}
remember

# The setup flags, checked before anything is touched.
if [ -n "$PUSH_URL" ] && [ "$PUSH_URL" != none ]; then
    [[ "$PUSH_URL" =~ ^https://[A-Za-z0-9.-]+(:[0-9]{1,5})?(/[A-Za-z0-9._~/-]*)?$ ]] \
        || die "--push-url must be an https address such as https://push.example.org/, or none"
    PUSH_URL="${PUSH_URL%/}/"
    [ "$NOTIFICATIONS" != off ] || die "--push-url needs notifications on; it is not used while they are off"
    NOTIFICATIONS=on
fi

# ---- What is being deployed --------------------------------------------------------------------------

git -C "$ROOT_DIR" rev-parse --git-dir >/dev/null 2>&1 || die "$ROOT_DIR is not a git repository"
SHA="$(git -C "$ROOT_DIR" rev-parse --verify --quiet "$REF^{commit}")" \
    || die "'$REF' is not a commit, tag or branch of this repository"
SHORT="$(git -C "$ROOT_DIR" rev-parse --short=7 "$SHA")"
SUBJECT="$(git -C "$ROOT_DIR" log -1 --format=%s "$SHA")"
BRANCH="$(git -C "$ROOT_DIR" branch --show-current)"

if [ "$SHA" = "$(git -C "$ROOT_DIR" rev-parse HEAD)" ] && [ -n "$(git -C "$ROOT_DIR" status --porcelain)" ]; then
    warn "the working tree has uncommitted changes; they are NOT part of this deploy, only commit $SHORT is"
fi

# The wire protocol: RaindropServer.Grpc compiles it from the sibling checkout, so it travels too.
PROTO_DIR="${PROTO_DIR:-$ROOT_DIR/../RaindropProto}"
git -C "$PROTO_DIR" rev-parse --git-dir >/dev/null 2>&1 \
    || die "$PROTO_DIR is not a RaindropProto checkout; clone it next to this repository, or pass --proto-dir"
[ -f "$PROTO_DIR/raindrop/v1/server.proto" ] || die "$PROTO_DIR does not look like RaindropProto (no raindrop/v1/server.proto)"
PROTO_SHA="$(git -C "$PROTO_DIR" rev-parse --verify --quiet "$PROTO_REF^{commit}")" \
    || die "'$PROTO_REF' is not a commit, tag or branch of $PROTO_DIR"
PROTO_SHORT="$(git -C "$PROTO_DIR" rev-parse --short=7 "$PROTO_SHA")"
if [ "$PROTO_SHA" = "$(git -C "$PROTO_DIR" rev-parse HEAD)" ] && [ -n "$(git -C "$PROTO_DIR" status --porcelain)" ]; then
    warn "RaindropProto has uncommitted changes; they are NOT part of this deploy, only commit $PROTO_SHORT is"
fi

# ---- Talking to the server ---------------------------------------------------------------------------

TARGET="$SSH_USER@$HOST"
# One connection, opened once and reused, so a password or key passphrase is asked for once per run
# rather than once per command. The socket lives under /tmp because unix socket paths are short
# (about 104 characters) and $TMPDIR on a Mac is not. Host keys are checked as usual: nothing here
# turns that off.
CTL_DIR="$(mktemp -d /tmp/raindrop-deploy.XXXXXX)"
SSH_OPTS=(-o ControlMaster=auto -o "ControlPath=$CTL_DIR/%C" -o ControlPersist=300
          -o ConnectTimeout=10 -o ServerAliveInterval=15 -o ServerAliveCountMax=8 -o LogLevel=ERROR)

BUILD_DIR=""
cleanup() {
    ssh "${SSH_OPTS[@]}" -O exit "$TARGET" >/dev/null 2>&1 || true
    rm -rf "$CTL_DIR" ${BUILD_DIR:+"$BUILD_DIR"}
}
trap cleanup EXIT

# The address to use in URLs, which differs from $HOST when that is a name from ~/.ssh/config.
HOST_ADDR="$(ssh -G "$TARGET" 2>/dev/null | sed -n 's/^hostname //p' | head -n 1)"
HOST_ADDR="${HOST_ADDR:-$HOST}"

# Wraps a value in single quotes so it survives the remote shell.
sq() { printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\\\\''/g")"; }

# The part that runs on the server. It is sent over stdin and run from a temporary file rather than
# with `bash -s`, because a command inside it that reads stdin would otherwise swallow the rest of it.
# Progress goes to stderr, which reaches the terminal live; answers this script needs go to stdout.
read -r -d '' REMOTE_SCRIPT <<'REMOTE' || true
set -euo pipefail

mode="$1"
app="$2"
shift 2

say()  { printf '  %s\n' "$*" >&2; }
warn() { printf '  ! %s\n' "$*" >&2; }
die()  { printf '  ✗ %s\n' "$*" >&2; exit 1; }

case "$app" in
    /*) ;;
    *)  app="$HOME/$app" ;;
esac
app="${app%/}"
if [ -z "$app" ] || [ "$app" = "$HOME" ]; then
    die "'$app' cannot be the deploy directory; give it a directory of its own"
fi

need_docker() {
    command -v docker >/dev/null 2>&1 || die "docker is not installed for $(id -un) on this machine"
    local err
    err="$(docker info 2>&1 >/dev/null)" || die "docker is not usable as $(id -un): $(printf '%s' "$err" | head -n 1)
      If that is a permission error: sudo usermod -aG docker $(id -un), then log out and back in."
    docker compose version >/dev/null 2>&1 \
        || die "the Docker Compose v2 plugin is missing ('docker compose version' fails). Debian/Ubuntu: apt install docker-compose-plugin"
}

# A value from the server's .env, read as compose reads it (a # starts a comment only after a space),
# for what is needed outside of compose: the port, the setup's answers and the state of the secrets.
env_value() {
    [ -f "$app/.env" ] || return 0
    tr -d '\r' < "$app/.env" \
        | sed -n "s/^[[:space:]]*$1[[:space:]]*=//p" | tail -n 1 \
        | sed -e "s/^[[:space:]]*\"\([^\"]*\)\".*\$/\1/" -e t \
              -e "s/^[[:space:]]*'\([^']*\)'.*\$/\1/" -e t \
              -e 's/[[:space:]]#.*$//' -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//'
}

rand_hex() { head -c "$1" /dev/urandom | od -An -tx1 | tr -d ' \n'; }

# set_env <name> <value>: sets one setting in .env (in the current directory), keeping everything else
# and the file's mode. The values deploy.sh passes are checked plain words and URLs.
set_env() {
    local name="$1" value="$2"
    if grep -q "^$name=" .env; then
        sed -i "s#^$name=.*#$name=$value#" .env
    else
        # A file edited by hand may not end in a newline.
        [ -z "$(tail -c 1 .env)" ] || echo >> .env
        printf '%s=%s\n' "$name" "$value" >> .env
    fi
}
rand_b64() { head -c "$1" /dev/urandom | base64 | tr -d '\n'; }

# SHA-256 of every LiveKit secret shipped in this repository's raindrop.json, which releases up to
# 26.12.0 Beta 2 carried. Anybody can read those, so a .env holding one gets a new secret.
PUBLISHED_LIVEKIT_SECRETS="b465324a4847605aefcf0ab6bb47473703bdd6c755b06097e17efb8190a2f2e3"

is_published() {
    local hash
    hash="$(printf '%s' "$1" | sha256sum | cut -d' ' -f1)"
    [[ " $PUBLISHED_LIVEKIT_SECRETS " == *" $hash "* ]]
}

# True for an address of this machine other than loopback. Earlier versions of deploy.sh gave LiveKit the
# server's LAN address, which Raindrop's relay then left as it was for clients that cannot reach it.
is_own_address() {
    [ -n "$1" ] && [[ " $(hostname -I 2>/dev/null || true) " == *" $1 "* ]]
}

# What deploy.sh has to generate in this server's .env, one "<name> <why>" line each. The database
# password is written only before data/postgres exists: the database keeps the one it was made with.
env_gaps() {
    local secret
    secret="$(env_value LIVEKIT_API_SECRET)"
    if [ -z "$secret" ]; then
        echo "LIVEKIT_API_SECRET it has none"
    elif is_published "$secret"; then
        echo "LIVEKIT_API_SECRET the one it has was published with earlier releases"
    elif [ "${#secret}" -lt 32 ]; then
        echo "LIVEKIT_API_SECRET the one it has is too short for the server to accept"
    fi
    if is_own_address "$(env_value LIVEKIT_NODE_IP)"; then
        echo "LIVEKIT_NODE_IP it is this machine's own address, which clients on other networks may not reach"
    fi
    [ -n "$(env_value MSSQL_SA_PASSWORD)" ] || echo "MSSQL_SA_PASSWORD it has none"
    if [ ! -e "$app/data/postgres" ]; then
        case "$(env_value POSTGRES_PASSWORD | tr 'A-Z' 'a-z')" in
            "")        echo "POSTGRES_PASSWORD it has none" ;;
            change-me) echo "POSTGRES_PASSWORD it is still the placeholder" ;;
        esac
    fi
}

# Fills those gaps in ./.env, so that nobody has to edit it by hand.
fill_env() {
    local gaps name why
    gaps="$(env_gaps)"
    [ -n "$gaps" ] || return 0
    while read -r name why; do
        say "Generating $name in .env: $why"
        case "$name" in
            LIVEKIT_API_SECRET) set_env "$name" "$(rand_b64 48)" ;;
            LIVEKIT_NODE_IP)    set_env "$name" 127.0.0.1 ;;
            MSSQL_SA_PASSWORD)  set_env "$name" "Rd-$(rand_hex 16)" ;;
            POSTGRES_PASSWORD)  set_env "$name" "$(rand_hex 24)" ;;
        esac
    done <<< "$gaps"
}

# True while the LiveKit that is running was made with another key pair than .env now gives it.
livekit_pair_changed() {
    local cid running key
    cid="$(docker compose ps -q livekit 2>/dev/null | head -n 1)" || cid=""
    [ -n "$cid" ] || return 1
    running="$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$cid" | sed -n 's/^LIVEKIT_KEYS=//p')"
    key="$(env_value LIVEKIT_API_KEY)"
    [ "$running" != "${key:-raindrop}: $(env_value LIVEKIT_API_SECRET)" ]
}

write_env() {
    ( umask 077
      cat > .env.new <<EOF
# Created by deploy.sh on $(date -u +%Y-%m-%dT%H:%M:%SZ). Lives on this server only: deploy.sh never
# copies it anywhere, and later generates anew only a secret that is missing or unsafe. Back it up
# together with data/ - data/postgres was initialised with the password below, and losing it means
# losing access to that database.

POSTGRES_USER=raindrop
POSTGRES_PASSWORD=$(rand_hex 24)
POSTGRES_DB=raindrop
# Bound to loopback: Raindrop reaches Postgres over the compose network, so it needs no exposure to
# the LAN. Use plain 5432 to publish it.
POSTGRES_PORT=127.0.0.1:5432

# docker-compose.yml requires this even though the sqlserver service is not started here.
MSSQL_SA_PASSWORD=Rd-$(rand_hex 16)
MSSQL_PORT=1433

# Leave it: Raindrop points each client at the address that client reached it by. An address set here
# is given to every client as it is, so a LAN address cuts off everybody outside the LAN.
LIVEKIT_NODE_IP=127.0.0.1
LIVEKIT_API_KEY=raindrop
LIVEKIT_API_SECRET=$(rand_b64 48)

RAINDROP_PORT=5001

# DEVELOPMENT ONLY. deploy.sh refuses to deploy while this is true.
RAINDROP_DEV_WIPE_DATABASE=false
EOF
    )
    mv .env.new .env
}

write_override() {
    cat > docker-compose.override.yml <<'YAML'
# Written by deploy.sh on every deploy; edits here are overwritten. Builds the server image from the
# source exported into ./src instead of from the directory holding this file (which also holds data/),
# and the wire protocol from the RaindropProto exported into ./proto.
services:
  server:
    build:
      context: ./src
      additional_contexts:
        raindrop_proto: ./proto
      labels:
        raindrop.deploy: "true"   # lets deploy.sh clean up superseded images without touching others
YAML
    # Phones are pushed through the gateway .env names (the setup asks for it). Added here rather than
    # in docker-compose.yml so a server without one is not handed an empty variable to warn about.
    local gateway
    gateway="$(env_value RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL)"
    if [ -n "$gateway" ]; then
        cat >> docker-compose.override.yml <<YAML
    environment:
      RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL: "$gateway"
YAML
    fi
    if [ -f data/push/gateway.env ]; then
        cat >> docker-compose.override.yml <<'YAML'
  pushgateway:
    build:
      context: ./src
      labels:
        raindrop.deploy: "true"
YAML
    fi
}

mode_check() {
    if [ -f /etc/raindrop/server.env ]; then
        die "this server runs Raindrop on bare metal; deploy it with --mode bare"
    fi
    need_docker
    local probe="$app" free_kb
    while [ ! -d "$probe" ]; do probe="$(dirname "$probe")"; done
    free_kb="$(df -Pk "$probe" | awk 'NR==2 {print $4}')"
    say "docker $(docker version --format '{{.Server.Version}}' 2>/dev/null || echo '?'), compose $(docker compose version --short 2>/dev/null || echo '?'), $(uname -m), $((free_kb / 1048576)) GB free"
    if [ "$free_kb" -lt 3145728 ]; then
        warn "less than 3 GB free: the first build pulls about 1 GB of base images"
    fi

    local port cid running=no
    port="$(env_value RAINDROP_PORT)"
    if [ -f "$app/docker-compose.yml" ]; then
        cid="$(cd "$app" && docker compose ps -q server 2>/dev/null | head -n 1)" || cid=""
        if [ -n "$cid" ] && [ "$(docker inspect -f '{{.State.Running}}' "$cid" 2>/dev/null)" = true ]; then running=yes; fi
    fi
    printf 'env=%s\n' "$([ -f "$app/.env" ] && echo present || echo missing)"
    if [ -f "$app/.env" ]; then env_gaps | sed 's/^/generate=/'; fi
    printf 'port=%s\n' "${port:-5001}"
    printf 'running=%s\n' "$running"
    printf 'deployed=%s\n' "$(sed -n 's/^sha=//p' "$app/.deployed" 2>/dev/null | head -n 1)"
    # The setup answers this server already has; empty when it was never asked. The older name for the
    # push gateway, from before notifications could be switched off, still counts.
    printf 'notifications=%s\n' "$(env_value RAINDROP_NOTIFICATIONS_ENABLED)"
    local push
    push="$(env_value RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL)"
    printf 'push_url=%s\n' "${push:-$(env_value RAINDROP_PUSH_GATEWAY_URL)}"
}

mode_deploy() {
    local sha="$1" proto_sha="$2" notifications="$3" push_url="$4"
    need_docker
    case "$notifications" in true|false) ;; *) die "notifications must be true or false, not '$notifications'" ;; esac
    case "$push_url" in -|https://*) ;; *) die "the push gateway must be an https address, not '$push_url'" ;; esac
    case "$sha" in ""|*[!0-9a-f]*) die "'$sha' is not a commit id" ;; esac
    case "$proto_sha" in ""|*[!0-9a-f]*) die "'$proto_sha' is not a commit id" ;; esac

    mkdir -p "$app"
    cd "$app"

    # One deploy at a time. flock lets go when the process ends, so a killed deploy leaves no stale lock.
    if command -v flock >/dev/null 2>&1; then
        exec 9> .deploy.lock
        flock -n 9 || die "another deploy is already running in $app"
    fi
    trap 'rm -rf "$app/.incoming" "$app/src.new" "$app/proto.new" "$app/.env.new"' EXIT

    local tarball=".incoming/$sha.tar.gz"
    [ -s "$tarball" ] || die "the uploaded source ($tarball) is missing"

    say "Unpacking the source"
    rm -rf src.new
    mkdir src.new
    tar -xzf "$tarball" -C src.new
    [ -f src.new/docker-compose.yml ] && [ -f src.new/ServerCli/Dockerfile ] \
        || die "the uploaded source is not a RaindropServer checkout"

    local proto_tarball=".incoming/proto-$proto_sha.tar.gz"
    [ -s "$proto_tarball" ] || die "the uploaded wire protocol ($proto_tarball) is missing"
    rm -rf proto.new
    mkdir proto.new
    tar -xzf "$proto_tarball" -C proto.new
    [ -f proto.new/raindrop/v1/server.proto ] || die "the uploaded wire protocol is not a RaindropProto checkout"

    if [ ! -f .env ]; then
        if [ -e data/postgres ]; then
            die ".env is missing but data/postgres exists. Its database password came from the .env that is gone, and a newly generated one would lock the server out of its own data. Restore .env from a backup, or move data/ aside to start from scratch."
        fi
        say "No .env yet: generating one with fresh passwords (mode 600)"
        write_env
    fi
    fill_env

    # The setup's answers, kept in .env so the next deploy keeps them without asking.
    if ! grep -q '^# The server.s setup' .env; then
        printf '\n# The server'"'"'s setup, answered when deploy.sh asked (./deploy.sh --setup asks again).\n' >> .env
    fi
    set_env RAINDROP_NOTIFICATIONS_ENABLED "$notifications"
    set_env RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL "$([ "$push_url" = - ] && echo "" || echo "$push_url")"
    sed -i '/^RAINDROP_PUSH_GATEWAY_URL=/d; /^# Where phones are pushed through (push-setup.sh)\.$/d' .env

    # Judge the new compose file against this server's .env before any live file is replaced.
    say "Checking the configuration"
    local cfg
    cfg="$(docker compose -f src.new/docker-compose.yml --project-directory "$app" config 2>&1)" || {
        printf '%s\n' "$cfg" | sed 's/^/    /' >&2
        die "docker compose rejects this configuration (above). Fix $app/.env on the server, or the compose file, and deploy again."
    }
    cfg_value() {
        printf '%s\n' "$cfg" | sed -n "s/^[[:space:]]*$1:[[:space:]]*//p" | head -n 1 \
            | sed -e 's/^"\(.*\)"$/\1/' -e "s/^'\(.*\)'\$/\1/"
    }
    local problems="" value
    value="$(cfg_value RAINDROP_DEV_WIPE_DATABASE | tr 'A-Z' 'a-z')"
    case "$value" in
        true|yes|on|y|1) problems="$problems
    - RAINDROP_DEV_WIPE_DATABASE is on: the server would drop every table each time it starts. Remove it from $app/.env." ;;
    esac
    value="$(cfg_value POSTGRES_PASSWORD | tr 'A-Z' 'a-z')"
    if [ "$value" = "change-me" ]; then
        problems="$problems
    - POSTGRES_PASSWORD is still the .env.example placeholder, and data/postgres was created with it. Change the password in the database (ALTER USER) and in $app/.env."
    fi
    if [ -f docker-compose.override.yml ] && ! grep -q '^# Written by deploy.sh' docker-compose.override.yml; then
        problems="$problems
    - $app/docker-compose.override.yml exists and was not written by deploy.sh, which needs that file name to point the build at src/. Move it aside."
    fi
    if [ -n "$problems" ]; then
        printf '  ✗ Not deploying:%s\n' "$problems" >&2
        exit 1
    fi

    say "Installing the new source"
    rm -rf src.old proto.old
    [ -d src ] && mv src src.old
    [ -d proto ] && mv proto proto.old
    mv src.new src
    mv proto.new proto
    rm -rf src.old proto.old
    cp src/docker-compose.yml src/livekit.yaml .
    write_override

    say "Building the image (the running server keeps serving until this succeeds)"
    docker compose build server

    # The image runs as a non-root user (APP_UID, as its Dockerfile says), and Docker creates a missing
    # bind-mount directory owned by root, so on Linux the server could not write its certificate, key
    # or attachments. Docker Desktop hides this. Fix the owner from inside a throwaway container, which
    # needs no sudo; only entries with the wrong owner are touched, so it is instant once right.
    say "Making data/server writable for the container's user"
    docker compose run --rm -T --no-deps --user 0 --entrypoint sh server -c \
        'find /app/data \( ! -uid "$APP_UID" -o ! -gid "$APP_UID" \) -exec chown "$APP_UID:$APP_UID" {} +' >&2 \
        || warn "could not change the owner of data/server; if the server then cannot write its certificate and key, chown data/server to the container's user by hand"

    # The whole configuration — raindrop.json's defaults, this .env, and everything they name that can
    # be asked (the media server, the push gateway) — checked by the new image itself, before the
    # running server is replaced. A configuration the new server would refuse stops the deploy here.
    say "Checking the configuration with the new server (ServerCli check)"
    # LiveKit takes its key pair when its container is made, and the `up` below is what remakes it. Asked
    # before that it would refuse a new pair, so asking is left to the server's own start, which stops on
    # a refusal.
    local ask=""
    if livekit_pair_changed; then
        ask=RAINDROP_VOICE_STARTUP_CHECK=off
        say "LiveKit's key or secret changed: it restarts with the server, which checks the new pair as it starts"
    fi
    if ! docker compose run --rm --no-deps -T ${ask:+-e "$ask"} server check >&2; then
        die "the new server's configuration check failed (above). The running server was left alone. Fix $app/.env (or run ./deploy.sh --setup) and deploy again."
    fi

    say "Starting the stack"
    docker compose up -d server

    # The push gateway, where this machine runs one (push-setup.sh): data/push/gateway.env says so.
    if [ -f data/push/gateway.env ]; then
        say "Building and starting the push gateway"
        docker compose --profile push build pushgateway
        docker compose --profile push up -d pushgateway
    fi

    docker image prune -f --filter 'label=raindrop.deploy=true' >/dev/null 2>&1 || true
}

# Written only once the new server has answered, so .deployed always names the last release known to
# work, which is what a rollback wants.
mode_record() {
    local sha="$1" ref="$2" proto_sha="$3" now
    now="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    cd "$app"
    printf 'sha=%s\nref=%s\nproto=%s\ntime=%s\n' "$sha" "$ref" "$proto_sha" "$now" > .deployed
    printf '%s %s (%s) proto %s\n' "$now" "$sha" "$ref" "$proto_sha" >> deploy.log
}

# Asks the running server for its handshake from inside its own container, as key=value lines. Prints
# nothing while it is not answering.
mode_probe() {
    local cid=""
    [ -f "$app/docker-compose.yml" ] || return 0
    cd "$app"
    cid="$(docker compose ps -q server 2>/dev/null | head -n 1)" || cid=""
    [ -n "$cid" ] || return 0
    # Only an image that sets SERVERCLI_HAS_PROBE has the probe command: an older ServerCli would ignore
    # the argument and try to start a second server inside the container.
    docker compose exec -T server sh -c \
        '[ -n "${SERVERCLI_HAS_PROBE:-}" ] && exec dotnet ServerCli.dll probe https://127.0.0.1:5001' 2>/dev/null || true
}

mode_status() {
    local cid=""
    if [ -f "$app/docker-compose.yml" ]; then
        cid="$(cd "$app" && docker compose ps -q server 2>/dev/null | head -n 1)" || cid=""
    fi
    if [ -z "$cid" ]; then
        echo "state=missing restarts=0"
    else
        docker inspect -f 'state={{.State.Status}} restarts={{.RestartCount}}' "$cid"
    fi
}

mode_logs() {
    cd "$app"
    docker compose ps >&2 || true
    docker compose logs --no-color --tail 80 server >&2 || true
}

# Where the dashboard is published and the one-time code its first visit asks for, while nobody has set
# it up. Prints nothing once somebody has.
mode_dashboard() {
    [ -f "$app/docker-compose.yml" ] || return 0
    cd "$app"
    [ ! -e data/server/dashboard-account.json ] || return 0
    local code publish
    code="$(docker compose logs --no-color server 2>/dev/null \
        | sed -n 's/.*Dashboard setup code: \([^ ]*\).*/\1/p' | tail -n 1)"
    [ -n "$code" ] || return 0
    publish="$(env_value RAINDROP_DASHBOARD_PUBLISH)"
    printf 'publish=%s\ncode=%s\n' "${publish:-5002}" "$code"
}

case "$mode" in
    check)  mode_check ;;
    deploy) mode_deploy "$@" ;;
    record) mode_record "$@" ;;
    status) mode_status ;;
    logs)   mode_logs ;;
    probe)  mode_probe ;;
    dashboard) mode_dashboard ;;
    *)      die "unknown mode '$mode'" ;;
esac
REMOTE

# run_remote <mode> [args...]: runs REMOTE_SCRIPT on the server; the deploy directory is always the
# first argument after the mode.
run_remote() {
    local mode="$1" args="" a
    shift
    for a in "$mode" "$REMOTE_DIR" "$@"; do args="$args $(sq "$a")"; done
    local script="$REMOTE_SCRIPT"
    [ "$MODE" != bare ] || script="$(cat "$ROOT_DIR/deploy-bare-metal.sh")"
    ssh "${SSH_OPTS[@]}" "$TARGET" \
        'f=$(mktemp) && cat > "$f" && bash "$f"'"$args"'; rc=$?; rm -f "$f"; exit $rc' \
        <<< "$script"
}

probe_field() { sed -n "s/^$1=//p" | head -n 1; }
server_info() { run_remote probe 2>/dev/null || true; }

# ---- Look at the server ------------------------------------------------------------------------------

log "Connecting to $TARGET"
if ! ssh -n "${SSH_OPTS[@]}" "$TARGET" true; then
    fail "could not open an SSH connection to $TARGET"
    echo "  - First time from this machine? Connect once by hand so ssh records the host key: ssh $TARGET" >&2
    echo "  - Asked for a password on every run? Install a key: ssh-keygen -t ed25519, then ssh-copy-id $TARGET" >&2
    exit 1
fi

log "Checking the server"
STATE="$(run_remote check)" || exit 1
state() { printf '%s\n' "$STATE" | sed -n "s/^$1=//p" | head -n 1; }
PORT="$(state port)"
[[ "$PORT" =~ ^[0-9]{1,5}$ ]] || die "the server's .env has RAINDROP_PORT='$PORT', which is not a port number"
LAST_GOOD="$(state deployed)"
GENERATE="$(printf '%s\n' "$STATE" | sed -n 's/^generate=//p')"

BEFORE_INFO=""
if [ "$(state running)" = yes ]; then BEFORE_INFO="$(server_info)"; fi
BEFORE_KEY="$(printf '%s\n' "$BEFORE_INFO" | probe_field identityKey)"
BEFORE_FINGERPRINT="$(printf '%s\n' "$BEFORE_INFO" | probe_field tlsFingerprint)"
if [ "$(state running)" = yes ] && [ -z "$BEFORE_KEY" ]; then
    warn "the running server did not say its identity key (it may be a release from before the probe command), so this deploy cannot check that the new one comes back with the same key. Compare the 'Server identity' line in its log by hand afterwards."
fi

# ---- The server's setup -----------------------------------------------------------------------------
#
# Questions about what the server does, asked here rather than left to an edited .env: on the first
# deploy, on the first one after a release adds a question, and whenever --setup asks for them again.
# The answers go into the server's .env, so every later deploy keeps them without asking.

# Where the docs live, for the links below: this repository's own on GitHub when origin is there, the
# local files otherwise.
DOCS="$ROOT_DIR/docs"
ORIGIN="$(git -C "$ROOT_DIR" remote get-url origin 2>/dev/null || true)"
if [[ "$ORIGIN" =~ github\.com[:/]([^/]+)/([^/.]+)(\.git)?$ ]]; then
    DOCS="https://github.com/${BASH_REMATCH[1]}/${BASH_REMATCH[2]}/blob/main/docs"
fi

heading() { printf '\n\033[1m%s\033[0m\n\n' "$1"; }

# Asks the push gateway at $1 how it is, from this machine. Prints what it found, and answers 0 when it
# is a working gateway, 1 when it answered but is not one, 2 when it could not be reached.
check_gateway() {
    local url="$1" body code
    command -v curl >/dev/null 2>&1 || { warn "curl is not installed here, so the gateway is not checked from this machine (the server checks it before it starts)"; return 0; }
    body="$(curl -sS -m 10 -w '\n%{http_code}' "${url}v1/health" 2>&1)" || {
        fail "could not reach ${url}v1/health from here: $(printf '%s' "$body" | tail -n 1)"
        echo "    Check the DNS record for the domain, and that the reverse proxy in front of the gateway is running." >&2
        return 2
    }
    code="$(printf '%s' "$body" | tail -n 1)"
    body="$(printf '%s' "$body" | sed '$d')"
    if [ "$code" = 522 ] || [ "$code" = 521 ]; then
        fail "Cloudflare could not reach your server for that domain (error $code)."
        echo "    The DNS record must be proxied and point at your server's PUBLIC address (not a LAN one like 192.168.x.x)," >&2
        echo "    and your router must forward ports 80 and 443 to the reverse proxy." >&2
        echo "    https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-5xx-errors/error-522/" >&2
        return 2
    fi
    if [ "$code" != 200 ] || ! printf '%s' "$body" | grep -q '"fcm"'; then
        fail "${url} answered (HTTP $code), but not as a Raindrop push gateway."
        echo "    The reverse proxy for that domain must forward to the gateway: this server's port 5003 (docs/push-gateway.md)." >&2
        return 1
    fi
    local apns=no fcm=no
    printf '%s' "$body" | grep -q '"apns": *true' && apns=yes
    printf '%s' "$body" | grep -q '"fcm": *true' && fcm=yes
    if [ "$apns" = no ] && [ "$fcm" = no ]; then
        fail "${url} is a push gateway, but it has no Apple or Google credentials yet, so it can push to nobody."
        echo "    Give it a Firebase service account and/or an APNs key with ./push-setup.sh, then answer again." >&2
        return 1
    fi
    ok "${url} is a push gateway: Android $([ "$fcm" = yes ] && echo yes || echo 'no (no Firebase service account)'), iPhone $([ "$apns" = yes ] && echo yes || echo 'no (no APNs key)')"
    return 0
}

ask_notifications() {
    heading "Notifications"
    cat <<TEXT
  Raindrop can keep each member's read state — the dots on servers and channels with something unread —
  let members mute a channel or a whole server, and tell them about new messages: on their computer,
  and on their phone while the app is running.

  What this server then keeps, for every member: how far they have read in each channel, what they
  muted, and, if you set up phone pushes below, an address for each of their phones. A notification
  never says what was written: messages are end-to-end encrypted, so all the server knows, and all a
  notification says, is who wrote in which channel.

  It is your choice as this server's owner, and it is off unless you turn it on. While it is off,
  members see no unread dots and no mute, and this server keeps none of the above.
    How it works:  $DOCS/notifications.md

TEXT
    local answer
    read -r -p "  Turn notifications on for this server? [y/N] " answer
    case "$answer" in
        y|Y|yes|YES) NOTIF=true ;;
        *) NOTIF=false; PUSH="-"; return ;;
    esac

    heading "Phone pushes (optional)"
    cat <<TEXT
  A phone stops apps it is not showing, so to tell a phone about a message that arrives while Raindrop
  is closed, this server has to push it through Apple (iPhones) or Google (Android). They take pushes
  only when they are signed with the credentials of the app itself, so pushes go through a push
  gateway: a small service, on a domain of your own, that holds those credentials. To have one:

  1. The credentials, for the same app your members install (a gateway can push only to its own app):
       Android: a Firebase project with the app added, and its service account's private key
         https://firebase.google.com/docs/cloud-messaging
         https://firebase.google.com/docs/admin/setup
       iPhone: an APNs key, which needs a paid Apple Developer Program membership
         https://developer.apple.com/documentation/usernotifications/establishing-a-token-based-connection-to-apns
  2. The gateway itself: ./push-setup.sh puts it on this same server, beside Raindrop, from those
     credentials, and the next deploy starts it.
         $DOCS/push-gateway.md
  3. A domain for it, such as push.example.org: a DNS record for your server's public address, and a
     reverse proxy with an HTTPS certificate that forwards to this server's port 5003.
         https://nginxproxymanager.com/guide/   or   https://caddyserver.com/docs/quick-starts/reverse-proxy
         https://letsencrypt.org/getting-started/
     Behind Cloudflare: make the record proxied, and point it at your public address, not a LAN one.

  Leave this empty for no phone pushes: computers are told about messages either way, and phones while
  the app is open. You can add a gateway later with ./deploy.sh --setup.

TEXT
    ask_push_url
}

# Asks for the gateway's address until it is a working one, or the owner chooses none.
ask_push_url() {
    local url choice
    while true; do
        read -r -p "  Your push gateway's address (https://...), or empty for none: " url
        if [ -z "$url" ]; then PUSH="-"; return; fi
        if ! [[ "$url" =~ ^https://[A-Za-z0-9.-]+(:[0-9]{1,5})?(/[A-Za-z0-9._~/-]*)?$ ]]; then
            fail "That is not an https address. It looks like https://push.example.org/ — the gateway must have HTTPS."
            continue
        fi
        url="${url%/}/"
        echo
        local found=0
        if check_gateway "$url"; then found=0; else found=$?; fi
        case "$found" in
            0) PUSH="$url"; return ;;
            2)
                read -r -p "  [r]e-enter it, [k]eep it anyway (the server checks it again before it starts), or [n]o phone pushes? [r/k/n] " choice
                case "$choice" in
                    k|K) PUSH="$url"; return ;;
                    n|N) PUSH="-"; return ;;
                esac ;;
            *)
                read -r -p "  [r]e-enter it, or [n]o phone pushes? [r/n] " choice
                case "$choice" in n|N) PUSH="-"; return ;; esac ;;
        esac
    done
}

CURRENT_NOTIF="$(state notifications)"
CURRENT_PUSH="$(state push_url)"
NOTIF="${CURRENT_NOTIF:-}"
PUSH="${CURRENT_PUSH:--}"
SETUP_SOURCE="kept"

if [ -n "$NOTIFICATIONS" ]; then
    # Answered by the flags.
    SETUP_SOURCE="from the flags"
    if [ "$NOTIFICATIONS" = off ]; then NOTIF=false; PUSH="-"; else NOTIF=true; fi
    if [ "$PUSH_URL" = none ]; then
        PUSH="-"
    elif [ -n "$PUSH_URL" ]; then
        check_gateway "$PUSH_URL" || die "--push-url $PUSH_URL is not a working push gateway (above); fix it, or pass --push-url none"
        PUSH="$PUSH_URL"
    elif [ "$NOTIF" = true ] && [ -z "$CURRENT_PUSH" ] && [ -t 0 ] && ! $ASSUME_YES; then
        heading "Phone pushes (optional)"
        ask_push_url
    fi
elif $SETUP || [ -z "$CURRENT_NOTIF" ]; then
    if [ -t 0 ] && ! $ASSUME_YES; then
        SETUP_SOURCE="answered now"
        ask_notifications
    else
        # Nobody to ask: the default is off, which is what the server does without the setting anyway.
        NOTIF="${CURRENT_NOTIF:-false}"
        SETUP_SOURCE="not asked: no terminal, or --yes; ./deploy.sh --setup asks"
    fi
fi
NOTIF="${NOTIF:-false}"
[ "$NOTIF" = true ] || PUSH="-"

# ---- The plan ----------------------------------------------------------------------------------------

log "Plan"
# The checked-out branch says something about HEAD only; for a tag or another commit it would mislead.
WHAT="$REF"
if [ "$REF" = HEAD ] && [ -n "$BRANCH" ]; then WHAT="HEAD, branch $BRANCH"; fi
printf '  %-10s %s  "%s"  (%s)\n' "deploy" "$SHORT" "$SUBJECT" "$WHAT"
printf '  %-10s RaindropProto %s  "%s"\n' "protocol" "$PROTO_SHORT" "$(git -C "$PROTO_DIR" log -1 --format=%s "$PROTO_SHA")"
printf '  %-10s %s:%s  (%s, %s)\n' "to" "$TARGET" "$REMOTE_DIR" "$TARGET_NAME" \
    "$([ "$MODE" = bare ] && echo "bare metal, $(state rid)" || echo docker)"
if [ -n "$LAST_GOOD" ]; then
    printf '  %-10s %s (the last deploy that came up healthy)\n' "replaces" "${LAST_GOOD:0:7}"
else
    printf '  %-10s nothing recorded yet: a first deploy, or one made by hand\n' "replaces"
fi
if [ "$MODE" = bare ]; then
    if [ "$(state env)" = present ]; then
        printf '  %-10s kept in /etc/raindrop\n' "settings"
    else
        printf '  %-10s PostgreSQL, LiveKit and new passwords, installed from the server'"'"'s package manager\n' "install"
    fi
    printf '  %-10s never removed (/var/lib/raindrop and the database)\n' "data"
    [ "$(state sudo)" != password ] || printf '  %-10s sudo on the server will ask for %s'"'"'s password\n' "root" "$SSH_USER"
else
if [ -n "$GENERATE" ]; then
    printf '  %-10s kept, with a new value generated for:\n' ".env"
    while read -r name why; do printf '  %-10s %s, as %s\n' "" "$name" "$why"; done <<< "$GENERATE"
elif [ "$(state env)" = present ]; then
    printf '  %-10s kept as it is\n' ".env"
else
    printf '  %-10s missing: one will be created with generated passwords (mode 600, on the server only)\n' ".env"
fi
printf '  %-10s never touched\n' "data/"
fi
if [ "$NOTIF" = true ]; then
    if [ "$PUSH" = - ]; then
        printf '  %-10s on, without phone pushes (%s)\n' "notify" "$SETUP_SOURCE"
    else
        printf '  %-10s on, phone pushes through %s (%s)\n' "notify" "$PUSH" "$SETUP_SOURCE"
    fi
else
    printf '  %-10s off (%s)\n' "notify" "$SETUP_SOURCE"
fi
printf '  %-10s ServerCli check, on the new image, before the running server is replaced\n' "checked by"

if $DRY_RUN; then
    log "Dry run: nothing was changed on the server"
    exit 0
fi

if ! $ASSUME_YES; then
    [ -t 0 ] || die "no terminal to ask on; pass --yes to deploy without confirmation"
    echo
    read -r -p "Deploy? [y/N] " confirm
    case "$confirm" in
        y|Y|yes|YES) ;;
        *) echo "Aborted; nothing was changed."; exit 1 ;;
    esac
fi

# ---- Deploy ------------------------------------------------------------------------------------------

STARTED=$SECONDS   # after the prompt, so the time reported below is the deploy's and not how long you thought
# Uploads stdin into the deploy directory's .incoming/<name>. The directory is resolved against $HOME
# exactly as the remote scripts do, so both name the same place wherever the SSH session starts.
upload() {
    ssh "${SSH_OPTS[@]}" "$TARGET" \
        "d=$(sq "$REMOTE_DIR"); case \$d in /*) ;; *) d=\$HOME/\$d ;; esac; mkdir -p \"\$d/.incoming\" && cat > \"\$d/.incoming/$1\""
}

deploy_bare() {
    local rid version
    rid="$(state rid)"
    [[ "$rid" =~ ^linux-(musl-)?(x64|arm64|arm)$ ]] || die "the server reported an unknown platform '$rid'"

    log "Building $SHORT for $rid on this machine"
    BUILD_DIR="$(mktemp -d "${TMPDIR:-/tmp}/raindrop-build.XXXXXX")"
    # The real path: macOS's temporary directory is behind a symlink, which breaks the protocol's code generation.
    BUILD_DIR="$(cd "$BUILD_DIR" && pwd -P)"
    mkdir -p "$BUILD_DIR/RaindropServer" "$BUILD_DIR/RaindropProto" "$BUILD_DIR/out"
    git -C "$ROOT_DIR" archive "$SHA" | tar -xf - -C "$BUILD_DIR/RaindropServer"
    git -C "$PROTO_DIR" archive "$PROTO_SHA" | tar -xf - -C "$BUILD_DIR/RaindropProto"
    dotnet publish "$BUILD_DIR/RaindropServer/ServerCli/ServerCli.csproj" -c Release -r "$rid" --self-contained \
        -o "$BUILD_DIR/out" --nologo -v quiet >&2 || die "the build failed (above); the server was not touched"
    cp "$BUILD_DIR/RaindropServer/livekit.yaml" "$BUILD_DIR/out/"
    # The one place the LiveKit version is pinned, for Docker and bare metal alike.
    version="$(sed -n 's|.*image: livekit/livekit-server:v\([0-9.]*\).*|\1|p' "$BUILD_DIR/RaindropServer/docker-compose.yml")"
    [ -n "$version" ] || die "docker-compose.yml names no LiveKit version"
    echo "$version" > "$BUILD_DIR/out/LIVEKIT_VERSION"

    log "Uploading the build"
    COPYFILE_DISABLE=1 tar --no-xattrs -czf - -C "$BUILD_DIR/out" . | upload "native-$SHA.tar.gz"
    upload "deploy-bare-metal.sh" < "$ROOT_DIR/deploy-bare-metal.sh"

    # What to run as root, left beside the build. It finds the deploy directory from its own place,
    # because under sudo $HOME may be root's.
    {
        echo '# Written by deploy.sh; installs the uploaded build.'
        echo 'dir="$(cd "$(dirname "$0")/.." && pwd)"'
        printf 'exec bash "$dir/.incoming/deploy-bare-metal.sh" deploy "$dir"'
        local a
        for a in "$SHA" "$REF" "$PROTO_SHA" "$NOTIF" "$PUSH"; do printf ' %s' "$(sq "$a")"; done
        echo
    } | upload "install.sh"

    log "Installing on $HOST_ADDR"
    local run="bash $REMOTE_DIR/.incoming/install.sh"
    case "$(state sudo)" in
        root) ssh -n "${SSH_OPTS[@]}" "$TARGET" "$run" ;;
        free) ssh -n "${SSH_OPTS[@]}" "$TARGET" "sudo $run" ;;
        *)
            if [ ! -t 0 ]; then
                fail "sudo on the server needs a password and there is no terminal to type it in. The build is uploaded; finish with:"
                printf '\n  ssh -t %s %s\n\n' "$TARGET" "$(sq "sudo $run")" >&2
                exit 1
            fi
            ssh -t "${SSH_OPTS[@]}" "$TARGET" "sudo $run" ;;
    esac
}

if [ "$MODE" = bare ]; then
    deploy_bare || { fail "the deploy stopped on the server (see above)."; exit 1; }
else
log "Uploading $SHORT, and RaindropProto $PROTO_SHORT"
# The directory is resolved against $HOME exactly as REMOTE_SCRIPT does, so both name the same place
# whatever directory the SSH session happens to start in.
git -C "$ROOT_DIR" archive --format=tar.gz "$SHA" \
    | ssh "${SSH_OPTS[@]}" "$TARGET" \
        "d=$(sq "$REMOTE_DIR"); case \$d in /*) ;; *) d=\$HOME/\$d ;; esac; mkdir -p \"\$d/.incoming\" && cat > \"\$d/.incoming/$SHA.tar.gz\""
git -C "$PROTO_DIR" archive --format=tar.gz "$PROTO_SHA" \
    | ssh "${SSH_OPTS[@]}" "$TARGET" \
        "d=$(sq "$REMOTE_DIR"); case \$d in /*) ;; *) d=\$HOME/\$d ;; esac; mkdir -p \"\$d/.incoming\" && cat > \"\$d/.incoming/proto-$PROTO_SHA.tar.gz\""

log "Building and restarting on $HOST_ADDR"
if ! run_remote deploy "$SHA" "$PROTO_SHA" "$NOTIF" "$PUSH"; then
    fail "the deploy stopped on the server (see above). The running server was left alone unless the output reached 'Starting the stack'."
    exit 1
fi

fi

log "Waiting for the server to answer (up to ${HEALTH_TIMEOUT}s)"
HEALTHY=false
DEADLINE=$((SECONDS + HEALTH_TIMEOUT))
GRACE_ENDS=$((SECONDS + CRASH_LOOP_GRACE))
while [ "$SECONDS" -lt "$DEADLINE" ]; do
    AFTER_INFO="$(server_info)"
    if [[ "$AFTER_INFO" == *identityKey=?* ]]; then HEALTHY=true; break; fi

    STATUS="$(run_remote status 2>/dev/null || true)"
    RESTARTS="$(printf '%s\n' "$STATUS" | sed -n 's/.*restarts=\([0-9]*\).*/\1/p' | head -n 1)"
    case "$STATUS" in
        *state=exited*|*state=dead*|*state=missing*) break ;;
    esac
    # `unless-stopped` restarts a server that refuses to start, so a crash shows as a restart count. The
    # server exits when it cannot reach its database and leaves the retrying to Docker, so a first start
    # can restart a few times and then be fine; only a server still restarting after a grace period is
    # called a crash loop.
    if [ "${RESTARTS:-0}" -ge 3 ] && [ "$SECONDS" -ge "$GRACE_ENDS" ]; then break; fi
    sleep 3
done

if ! $HEALTHY; then
    fail "the new server did not come up. The last lines of its log:"
    run_remote logs || true
    echo >&2
    if [ "$LAST_GOOD" = "$SHA" ]; then
        echo "  This is the commit that last came up healthy here, so the code did not change: look at the log above and at the server's .env." >&2
    elif [ -n "$LAST_GOOD" ]; then
        echo "  If the log points at this release rather than at the server's .env, go back to the last one that worked: ./deploy.sh --ref ${LAST_GOOD:0:7}" >&2
    fi
    exit 1
fi

AFTER_KEY="$(printf '%s\n' "$AFTER_INFO" | probe_field identityKey)"
AFTER_FINGERPRINT="$(printf '%s\n' "$AFTER_INFO" | probe_field tlsFingerprint)"

# Checked before anything is called a success or recorded: a server that came back as a different
# server has not been deployed, whatever it answers, and must not become the "last good" release.
if [ -n "$BEFORE_KEY" ] && [ "$BEFORE_KEY" != "$AFTER_KEY" ]; then
    fail "THE SERVER CAME BACK WITH A DIFFERENT IDENTITY KEY. Clients that pinned this server will refuse to connect."
    echo "  data/server on the server was empty or not mounted when the container started." >&2
    echo "  Restore data/server from a backup (server-identity.key and raindrop.pfx) and deploy again; do not let clients pin the new key." >&2
    echo "  This release was not recorded as deployed." >&2
    exit 1
fi

run_remote record "$SHA" "$REF" "$PROTO_SHA"
ok "Deployed $SHORT to $TARGET in $((SECONDS - STARTED))s"

echo
printf '  %-13s https://%s:%s\n' "Server" "$HOST_ADDR" "$PORT"
printf '  %-13s %s\n' "Fingerprint" "$AFTER_FINGERPRINT"
if [ "$MODE" = bare ]; then
    printf '  %-13s %s, on the server\n' "Logs" "journalctl -u raindrop -f (OpenRC: /var/log/raindrop.log)"
else
    printf '  %-13s ssh %s '"'"'cd %s && docker compose logs -f server'"'"'\n' "Logs" "$TARGET" "$REMOTE_DIR"
fi
if [ "$MODE" = docker ] && { [ "$(state env)" != present ] || [ -n "$GENERATE" ]; }; then
    printf '  %-13s %s:%s/.env — back it up together with data/\n' "Passwords" "$TARGET" "$REMOTE_DIR"
fi

# What only the owner can do: finish the dashboard's setup, and on a first deploy open the ports.
DASHBOARD="$(run_remote dashboard 2>/dev/null || true)"
SETUP_CODE="$(printf '%s\n' "$DASHBOARD" | probe_field code)"
if [ -n "$SETUP_CODE" ]; then
    PUBLISH="$(printf '%s\n' "$DASHBOARD" | probe_field publish)"
    case "$PUBLISH" in
        127.0.0.1:*) DASHBOARD_URL="https://127.0.0.1:${PUBLISH##*:} after: ssh -L ${PUBLISH##*:}:127.0.0.1:${PUBLISH##*:} $TARGET" ;;
        0.0.0.0:*)   DASHBOARD_URL="https://$HOST_ADDR:${PUBLISH##*:}" ;;
        *:*)         DASHBOARD_URL="https://$PUBLISH" ;;
        *)           DASHBOARD_URL="https://$HOST_ADDR:$PUBLISH" ;;
    esac
    printf '  %-13s %s\n' "Dashboard" "$DASHBOARD_URL"
    printf '  %-13s %s (enter it there to choose a username and password)\n' "Setup code" "$SETUP_CODE"
fi
if [ -z "$LAST_GOOD" ]; then
    printf '  %-13s %s/tcp, 7881/tcp and 7882/udp to your members; never 5002 to the internet\n' "Ports to open" "$PORT"
fi
echo

if [ -z "$BEFORE_KEY" ]; then
    echo "  The server was not answering before this deploy, so there was no identity key to compare with."
    echo "  A client that connects now will pin the fingerprint above."
else
    ok "The identity key is unchanged: clients that pinned this server still trust it."
    if [ "$BEFORE_FINGERPRINT" != "$AFTER_FINGERPRINT" ]; then
        warn "The TLS certificate was replaced (its fingerprint changed). Clients follow that only because the identity key vouches for the new one."
    fi
fi
