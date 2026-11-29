#!/usr/bin/env bash
# Sets up phone pushes on a Docker host that deploy.sh deploys to: the push gateway (with the app's
# Firebase and/or APNs credentials) and the Raindrop server's pointer to it. Run it once, and again
# whenever a credential changes; then run ./deploy.sh, which builds and starts the gateway beside the
# server.
#
# Usage:
#   ./push-setup.sh --url https://push.example.org/ \
#       --fcm-service-account ~/Downloads/raindrop-firebase-adminsdk.json
#   ./push-setup.sh --url https://push.example.org/ \
#       --apns-key ~/Downloads/AuthKey_ABCDE12345.p8 --apns-team-id TEAMID1234 [--apns-sandbox]
#   (both at once works too; a provider left out keeps whatever it had)
#
#   --url <https url>             where phones and the server reach the gateway: a reverse-proxy host
#                                 (e.g. nginx-proxy-manager) in front of this machine's port 5003
#   --fcm-service-account <json>  the Firebase service account's private key (Android pushes)
#   --apns-key <p8>               the APNs auth key, AuthKey_<KEYID>.p8 (iPhone pushes; needs the paid
#                                 Apple Developer Program). The key id is read from the file name
#   --apns-key-id <id>            only when the file was renamed
#   --apns-team-id <id>           the Apple team the key belongs to
#   --apns-bundle-id <id>         default com.raindrop.raindropClient
#   --apns-sandbox                for development-signed builds (Xcode installs); leave out for
#                                 TestFlight and the App Store
#   --host, --user, --dir         the Docker host, as for deploy.sh [DEPLOY_HOST, DEPLOY_USER, DEPLOY_DIR]
#
# What it writes on the host, under the deploy directory:
#   data/push/gateway.env         RAINDROP_GATEWAY_* settings. The gateway secret is generated the
#                                 first time and never changed afterwards: every phone's registration
#                                 is sealed with it.
#   data/push/service-account.json, data/push/AuthKey.p8   copied there, readable only by the gateway
#                                 (data/ is root's, so a throwaway container does the writing)
#   .env                          RAINDROP_PUSH_GATEWAY_URL, which deploy.sh hands to the server
#
# The credentials never go into git, the image, or any log.

set -euo pipefail

HOST="${DEPLOY_HOST:-192.168.0.106}"
SSH_USER="${DEPLOY_USER:-andrei}"
REMOTE_DIR="${DEPLOY_DIR:-raindrop}"
URL=""
FCM=""
APNS=""
APNS_KEY_ID=""
APNS_TEAM_ID=""
APNS_BUNDLE_ID="com.raindrop.raindropClient"
APNS_SANDBOX=false

ok()   { printf '\033[1;32m✓\033[0m %s\n' "$1"; }
die()  { printf '\033[1;31m✗\033[0m %s\n' "$1" >&2; exit 1; }
need() { [ "$#" -ge 2 ] || die "$1 needs a value"; }

while [ $# -gt 0 ]; do
    case "$1" in
        --url)                 need "$@"; URL="$2"; shift 2 ;;
        --fcm-service-account) need "$@"; FCM="$2"; shift 2 ;;
        --apns-key)            need "$@"; APNS="$2"; shift 2 ;;
        --apns-key-id)         need "$@"; APNS_KEY_ID="$2"; shift 2 ;;
        --apns-team-id)        need "$@"; APNS_TEAM_ID="$2"; shift 2 ;;
        --apns-bundle-id)      need "$@"; APNS_BUNDLE_ID="$2"; shift 2 ;;
        --apns-sandbox)        APNS_SANDBOX=true; shift ;;
        --host)                need "$@"; HOST="$2"; shift 2 ;;
        --user)                need "$@"; SSH_USER="$2"; shift 2 ;;
        --dir)                 need "$@"; REMOTE_DIR="$2"; shift 2 ;;
        -h|--help)             sed -n '2,33p' "$0"; exit 0 ;;
        *)                     die "unknown argument '$1' (try --help)" ;;
    esac
done

# ── Checked here, before anything is copied ──────────────────────────────────────────────────────────

[[ "$URL" =~ ^https://[A-Za-z0-9.-]+(:[0-9]+)?/?$ ]] \
    || die "--url must be the gateway's https address, e.g. https://push.example.org/"
URL="${URL%/}/"
[ -n "$FCM$APNS" ] || die "give --fcm-service-account, --apns-key, or both"
[[ "$HOST" =~ ^[A-Za-z0-9._-]+$ ]] || die "--host '$HOST' is not a plain host name or address"
[[ "$SSH_USER" =~ ^[a-z_][a-z0-9_-]*$ ]] || die "--user '$SSH_USER' is not a plain user name"
[[ "$REMOTE_DIR" =~ ^/?[A-Za-z0-9._/-]+$ && "$REMOTE_DIR" != *..* ]] || die "--dir '$REMOTE_DIR' is not a plain path"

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
    [[ "$APNS_KEY_ID" =~ ^[A-Z0-9]{10}$ ]] || die "--apns-key-id must be 10 letters or digits"
    [[ "$APNS_TEAM_ID" =~ ^[A-Z0-9]{10}$ ]] || die "--apns-team-id must be the 10-character Apple team id"
    ok "APNs key $APNS_KEY_ID for team $APNS_TEAM_ID ($([ "$APNS_SANDBOX" = true ] && echo sandbox || echo production))"
fi

TARGET="$SSH_USER@$HOST"
REMOTE="${REMOTE_DIR#\~/}"
ssh -o BatchMode=yes -o ConnectTimeout=10 "$TARGET" true \
    || die "cannot reach $TARGET over SSH without a password prompt"
ssh "$TARGET" "test -d '$REMOTE/data'" || die "$TARGET has no '$REMOTE/data' directory; run ./deploy.sh once first"

# ── Copying the credentials ──────────────────────────────────────────────────────────────────────────
#
# data/ belongs to root on the host (Docker made it), so everything is staged in a folder of this
# user's own and moved into data/push by a throwaway container, which needs no sudo.

STAGE="$REMOTE/.push-staging"
ssh "$TARGET" "rm -rf '$STAGE' && mkdir -m 700 '$STAGE'"
trap 'ssh "$TARGET" "rm -rf '"'$STAGE'"'" >/dev/null 2>&1 || true' EXIT
[ -n "$FCM" ] && scp -q "$FCM" "$TARGET:$STAGE/service-account.json" && ok "Copied the service account"
[ -n "$APNS" ] && scp -q "$APNS" "$TARGET:$STAGE/AuthKey.p8" && ok "Copied the APNs key"

# ── gateway.env, keeping the secret it already has ───────────────────────────────────────────────────

# ssh joins its arguments into one command line, where an empty one would vanish: "-" stands for none.
ssh "$TARGET" bash -s -- "$REMOTE" "$URL" "$([ -n "$FCM" ] && echo yes || echo -)" \
    "$([ -n "$APNS" ] && echo yes || echo -)" "${APNS_KEY_ID:--}" "${APNS_TEAM_ID:--}" \
    "${APNS_BUNDLE_ID:--}" "${APNS_SANDBOX:--}" <<'REMOTE_SCRIPT'
set -euo pipefail
none() { [ "$1" = - ] && echo "" || echo "$1"; }
dir="$1"; url="$2"; fcm="$(none "$3")"; apns="$(none "$4")"; key_id="$(none "$5")"; team_id="$(none "$6")"
bundle_id="$(none "$7")"; sandbox="$(none "$8")"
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

# The server's pointer to the gateway, which deploy.sh passes on.
touch .env
if grep -q '^RAINDROP_PUSH_GATEWAY_URL=' .env; then
    sed -i "s#^RAINDROP_PUSH_GATEWAY_URL=.*#RAINDROP_PUSH_GATEWAY_URL=$url#" .env
else
    printf '\n# Where phones are pushed through (push-setup.sh).\nRAINDROP_PUSH_GATEWAY_URL=%s\n' "$url" >> .env
fi
echo "configured: fcm=${fcm:-no} apns=${apns:-no}"
REMOTE_SCRIPT

ok "The gateway is configured on $TARGET, at $URL"
cat <<EOF

Next:
  1. A reverse-proxy host for ${URL#https://} pointing at http://$HOST:5003 (with a certificate).
  2. ./deploy.sh   — builds and starts the gateway beside the server, and points the server at it.
  3. Build the apps against it, with RAINDROP_PUSH_GATEWAYS set to this URL.
EOF
