#!/usr/bin/env bash
# Sets up a push gateway on the Docker host deploy.sh deploys to, beside the Raindrop server: the
# gateway that phone pushes go through (docs/push-gateway.md). Run it with no arguments and it explains
# each step and asks; the flags answer without asking. Run it again whenever a credential changes.
#
# The gateway holds the push credentials of the app your members install. Apple and Google only accept
# pushes signed with those, so a gateway can push only to its own app:
#   Android  the Firebase project's service-account key (the app must be built with that project)
#   iPhone   an APNs key, which needs a paid Apple Developer Program membership
#
# This only sets up the gateway. Whether the server uses it, and at which address, is the server's own
# setup: ./deploy.sh --setup asks, and checks that the address really answers as a gateway.
#
# Flags (all optional; without them it asks):
#   --fcm-service-account <json>  the Firebase service account's private key, for Android pushes
#   --apns-key <p8>               the APNs auth key, AuthKey_<KEYID>.p8, for iPhone pushes. The key id is
#                                 read from the file name
#   --apns-key-id <id>            only when the file was renamed
#   --apns-team-id <id>           the Apple team the key belongs to
#   --apns-bundle-id <id>         the iOS app's bundle id; read from ../RaindropClient when it is there
#   --apns-sandbox                for development-signed builds (installed from Xcode); leave out for
#                                 TestFlight and the App Store
#   --host, --user, --dir         where to, as for deploy.sh [DEPLOY_HOST, DEPLOY_USER, DEPLOY_DIR, or
#                                 what deploy.sh remembered in deploy.local.env]
#
# What it writes on the host, under the deploy directory (data/ is root's, so a throwaway container
# does the writing; no sudo):
#   data/push/gateway.env               the gateway's RAINDROP_GATEWAY_* settings. Its secret is made the
#                                       first time and kept on every later run: every phone's registration
#                                       is sealed with it
#   data/push/service-account.json, data/push/AuthKey.p8   readable only by the gateway
#
# A provider this run leaves out keeps what it had. The credentials never go into git, the image, or a log.

set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LOCAL_SETTINGS="$ROOT_DIR/deploy.local.env"
saved() { if [ -f "$LOCAL_SETTINGS" ]; then sed -n "s/^$1=//p" "$LOCAL_SETTINGS" | tail -n 1; fi; }

# The production server's: PROD_*, or the DEPLOY_* lines an earlier deploy.sh wrote.
prod() { local v; v="$(saved "PROD_$1")"; echo "${v:-$(saved "DEPLOY_$1")}"; }
HOST="${DEPLOY_HOST:-$(prod HOST)}"
SSH_USER="${DEPLOY_USER:-$(prod USER)}"
REMOTE_DIR="${DEPLOY_DIR:-$(prod DIR)}"
REMOTE_DIR="${REMOTE_DIR:-raindrop}"
FCM=""
APNS=""
APNS_KEY_ID=""
APNS_TEAM_ID=""
APNS_BUNDLE_ID=""
APNS_SANDBOX=""
GIVEN_FLAGS=false

ok()   { printf '\033[1;32m✓\033[0m %s\n' "$1"; }
fail() { printf '\033[1;31m✗\033[0m %s\n' "$1" >&2; }
die()  { fail "$1"; exit 1; }
need() { [ "$#" -ge 2 ] || die "$1 needs a value"; }
heading() { printf '\n\033[1m%s\033[0m\n\n' "$1"; }

while [ $# -gt 0 ]; do
    case "$1" in
        --fcm-service-account) need "$@"; FCM="$2"; GIVEN_FLAGS=true; shift 2 ;;
        --apns-key)            need "$@"; APNS="$2"; GIVEN_FLAGS=true; shift 2 ;;
        --apns-key-id)         need "$@"; APNS_KEY_ID="$2"; shift 2 ;;
        --apns-team-id)        need "$@"; APNS_TEAM_ID="$2"; shift 2 ;;
        --apns-bundle-id)      need "$@"; APNS_BUNDLE_ID="$2"; shift 2 ;;
        --apns-sandbox)        APNS_SANDBOX=true; shift ;;
        --host)                need "$@"; HOST="$2"; shift 2 ;;
        --user)                need "$@"; SSH_USER="$2"; shift 2 ;;
        --dir)                 need "$@"; REMOTE_DIR="$2"; shift 2 ;;
        -h|--help)             sed -n '2,36p' "$0"; exit 0 ;;
        *)                     die "unknown argument '$1' (try --help)" ;;
    esac
done

{ [ -n "$HOST" ] && [ -n "$SSH_USER" ]; } \
    || die "where to is not known yet: run ./deploy.sh once (it asks and remembers), or pass --host and --user"
[[ "$HOST" =~ ^[A-Za-z0-9._-]+$ ]] || die "--host '$HOST' is not a plain host name or address"
[[ "$SSH_USER" =~ ^[a-z_][a-z0-9_-]*$ ]] || die "--user '$SSH_USER' is not a plain user name"
[[ "$REMOTE_DIR" =~ ^/?[A-Za-z0-9._/-]+$ && "$REMOTE_DIR" != *..* ]] || die "--dir '$REMOTE_DIR' is not a plain path"

# The iOS app's bundle id, from the client checkout beside this one when there is one.
if [ -z "$APNS_BUNDLE_ID" ]; then
    project="$ROOT_DIR/../RaindropClient/apps/apple/project.yml"
    if [ -f "$project" ]; then
        # The app's own, not one of the extensions inside it, whose ids begin with it.
        APNS_BUNDLE_ID="$(sed -n -E 's/^ *PRODUCT_BUNDLE_IDENTIFIER: *"?([A-Za-z0-9.-]+)"? *$/\1/p' "$project" \
            | grep -vE 'Tests|Broadcast|LiveActivity|NotificationService' | head -n 1 || true)"
    fi
fi

# ── Asking, when no flags said what to do ────────────────────────────────────────────────────────────

ask() {  # ask <prompt>: one line from the terminal, with a leading ~ expanded
    local answer
    read -r -p "  $1: " answer
    printf '%s' "${answer/#\~/$HOME}"
}

if ! $GIVEN_FLAGS; then
    [ -t 0 ] || die "nothing to do: pass --fcm-service-account and/or --apns-key (or run it in a terminal to be asked)"

    heading "Push gateway on $SSH_USER@$HOST"
    cat <<'TEXT'
  The push gateway sends this server's phone pushes to Apple and Google. They accept pushes only when
  they are signed with the credentials of the app itself, so the gateway needs those credentials, for
  the same app your members install. Each push is encrypted for the one phone it is for, so the gateway,
  Apple and Google see nothing of what it says.

  Give it one or both of the following. Whichever you leave out keeps what it had before.
TEXT

    heading "Android: the Firebase service account"
    cat <<'TEXT'
  In the Firebase console, open the project the Android app was built with: Project settings →
  Service accounts → Generate new private key. That downloads a .json file; give its path here.
    https://firebase.google.com/docs/cloud-messaging
    https://firebase.google.com/docs/admin/setup
TEXT
    FCM="$(ask "Path to the service account's .json, or empty to skip")"

    heading "iPhone: the APNs key"
    cat <<'TEXT'
  Needs the paid Apple Developer Program. In Certificates, Identifiers & Profiles → Keys, create a key
  with "Apple Push Notifications service (APNs)" ticked, and download it: AuthKey_<KEYID>.p8. It can be
  downloaded only once, so keep it somewhere safe. The team id is on the account's Membership page.
    https://developer.apple.com/documentation/usernotifications/establishing-a-token-based-connection-to-apns
    https://developer.apple.com/account/resources/authkeys/list
TEXT
    APNS="$(ask "Path to the AuthKey_<KEYID>.p8, or empty to skip")"
    if [ -n "$APNS" ]; then
        APNS_TEAM_ID="$(ask "Your Apple team id (10 characters)")"
        [ -n "$APNS_BUNDLE_ID" ] || APNS_BUNDLE_ID="$(ask "The iOS app's bundle id (e.g. com.example.raindrop)")"
        echo "  Pushes to an app installed from Xcode go through Apple's sandbox; TestFlight and App Store"
        echo "  installs go through production. One gateway serves one of the two."
        read -r -p "  Is this gateway for apps installed from Xcode (sandbox)? [y/N] " answer
        case "$answer" in y|Y|yes|YES) APNS_SANDBOX=true ;; *) APNS_SANDBOX=false ;; esac
    fi
fi
APNS_SANDBOX="${APNS_SANDBOX:-false}"

# ── Checked here, before anything is copied ──────────────────────────────────────────────────────────

[ -n "$FCM$APNS" ] || die "nothing to set up: give a Firebase service account, an APNs key, or both"

if [ -n "$FCM" ]; then
    [ -f "$FCM" ] || die "$FCM does not exist"
    grep -q '"type": *"service_account"' "$FCM" && grep -q '"private_key"' "$FCM" \
        || die "$FCM is not a service account's private key (Firebase: Project settings → Service accounts → Generate new private key)"
    ok "Firebase service account for project $(sed -n 's/.*"project_id": *"\([^"]*\)".*/\1/p' "$FCM" | head -n 1)"
fi

if [ -n "$APNS" ]; then
    [ -f "$APNS" ] || die "$APNS does not exist"
    grep -q 'BEGIN PRIVATE KEY' "$APNS" || die "$APNS is not an APNs .p8 key"
    if [ -z "$APNS_KEY_ID" ]; then
        APNS_KEY_ID="$(basename "$APNS" | sed -n 's/^AuthKey_\([A-Z0-9]\{10\}\)\.p8$/\1/p')"
        [ -n "$APNS_KEY_ID" ] || die "cannot read the key id from the file name; pass --apns-key-id"
    fi
    [[ "$APNS_KEY_ID" =~ ^[A-Z0-9]{10}$ ]] || die "the APNs key id must be 10 letters or digits"
    [[ "$APNS_TEAM_ID" =~ ^[A-Z0-9]{10}$ ]] || die "the Apple team id must be 10 letters or digits (--apns-team-id)"
    [[ "$APNS_BUNDLE_ID" =~ ^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$ ]] \
        || die "the iOS bundle id '$APNS_BUNDLE_ID' is not a bundle id (--apns-bundle-id)"
    ok "APNs key $APNS_KEY_ID for team $APNS_TEAM_ID, app $APNS_BUNDLE_ID ($([ "$APNS_SANDBOX" = true ] && echo sandbox || echo production))"
fi

TARGET="$SSH_USER@$HOST"
REMOTE="${REMOTE_DIR#\~/}"
ssh -o BatchMode=yes -o ConnectTimeout=10 "$TARGET" true \
    || die "cannot reach $TARGET over SSH without a password prompt"
ssh "$TARGET" "test -d '$REMOTE/data'" || die "$TARGET has no '$REMOTE/data' directory; run ./deploy.sh once first"

# ── Copying the credentials ──────────────────────────────────────────────────────────────────────────

STAGE="$REMOTE/.push-staging"
ssh "$TARGET" "rm -rf '$STAGE' && mkdir -m 700 '$STAGE'"
trap 'ssh "$TARGET" "rm -rf '"'$STAGE'"'" >/dev/null 2>&1 || true' EXIT
if [ -n "$FCM" ]; then scp -q "$FCM" "$TARGET:$STAGE/service-account.json" && ok "Copied the service account"; fi
if [ -n "$APNS" ]; then scp -q "$APNS" "$TARGET:$STAGE/AuthKey.p8" && ok "Copied the APNs key"; fi

# ── gateway.env, keeping the secret it already has ───────────────────────────────────────────────────

# ssh joins its arguments into one command line, where an empty one would vanish: "-" stands for none.
ssh "$TARGET" bash -s -- "$REMOTE" "$([ -n "$FCM" ] && echo yes || echo -)" \
    "$([ -n "$APNS" ] && echo yes || echo -)" "${APNS_KEY_ID:--}" "${APNS_TEAM_ID:--}" \
    "${APNS_BUNDLE_ID:--}" "$APNS_SANDBOX" <<'REMOTE_SCRIPT'
set -euo pipefail
none() { [ "$1" = - ] && echo "" || echo "$1"; }
dir="$1"; fcm="$(none "$2")"; apns="$(none "$3")"; key_id="$(none "$4")"; team_id="$(none "$5")"
bundle_id="$(none "$6")"; sandbox="$7"
cd "$dir"
stage=.push-staging

# Any small image already on the host will do for the root-owned steps.
image="$(docker images --format '{{.Repository}}:{{.Tag}}' | grep -m1 -E '^(postgres|alpine|busybox)' || echo alpine:3)"
as_root() { docker run --rm -v "$PWD/data:/d" -v "$PWD/$stage:/s" --entrypoint sh "$image" -c "$1"; }

existing="$(as_root 'cat /d/push/gateway.env 2>/dev/null || true')"
value() { printf '%s\n' "$existing" | sed -n "s/^$1=//p" | tail -n 1; }

secret="$(value RAINDROP_GATEWAY_SECRET)"
[ -n "$secret" ] || secret="$(head -c 32 /dev/urandom | base64)"

# What a provider left out of this run had before stays as it was.
if [ -z "$fcm" ] && [ -n "$(value RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH)" ]; then fcm=yes; fi
if [ -z "$apns" ] && [ -n "$(value RAINDROP_GATEWAY_APNS_KEY_ID)" ]; then
    apns=yes; key_id="$(value RAINDROP_GATEWAY_APNS_KEY_ID)"; team_id="$(value RAINDROP_GATEWAY_APNS_TEAM_ID)"
    bundle_id="$(value RAINDROP_GATEWAY_APNS_BUNDLE_ID)"; sandbox="$(value RAINDROP_GATEWAY_APNS_SANDBOX)"
fi

umask 077
{
    echo "# Written by push-setup.sh. The secret seals every phone's registration: never change it."
    echo "RAINDROP_GATEWAY_SECRET=$secret"
    if [ "$fcm" = yes ]; then
        echo "RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH=/app/keys/service-account.json"
    fi
    if [ "$apns" = yes ]; then
        echo "RAINDROP_GATEWAY_APNS_KEY_PATH=/app/keys/AuthKey.p8"
        echo "RAINDROP_GATEWAY_APNS_KEY_ID=$key_id"
        echo "RAINDROP_GATEWAY_APNS_TEAM_ID=$team_id"
        echo "RAINDROP_GATEWAY_APNS_BUNDLE_ID=$bundle_id"
        echo "RAINDROP_GATEWAY_APNS_SANDBOX=$sandbox"
    fi
} > "$stage/gateway.env"

# Into data/push. The keys are readable only by the gateway's user (the .NET images' app user, 1654);
# gateway.env only by this user, since docker compose reads it here rather than the container. The
# folder stays traversable so deploy.sh can see that gateway.env exists, but not listable.
as_root "mkdir -p /d/push && cp /s/* /d/push/ && chown -R 1654:1654 /d/push \
    && chown $(id -u):$(id -g) /d/push/gateway.env && chmod 711 /d/push && chmod 600 /d/push/*"
echo "configured: android=${fcm:-no} iphone=${apns:-no}"
REMOTE_SCRIPT

ok "The push gateway is configured on $TARGET"
cat <<EOF

Next:
  1. A domain for the gateway (such as push.example.org): a DNS record for this server's public
     address, and a reverse-proxy host with an HTTPS certificate, forwarding to http://$HOST:5003.
  2. ./deploy.sh --setup  — starts the gateway beside the server, and asks whether the server should
     use it, at that domain. It checks that the domain really answers as a push gateway first.
  3. Build the apps with the same Firebase project (Android) and bundle id (iPhone) as these credentials.
EOF
