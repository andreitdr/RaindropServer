#!/usr/bin/env bash
# The part of deploy.sh that runs on a bare-metal server: Raindrop, PostgreSQL and LiveKit as the
# machine's own services, without Docker. deploy.sh uploads this file and calls it; it is not run by hand,
# except for the `sudo bash ... deploy` line deploy.sh prints when it has no terminal to ask for a password.
#
# Works on systemd and OpenRC, with apt, dnf, yum, zypper, pacman or apk.
#
#   /opt/raindrop          the server, replaced on every deploy (.previous keeps the one before)
#   /var/lib/raindrop      identity key, TLS certificate, attachments, dashboard account. Never removed.
#   /etc/raindrop          server.env and livekit.env (secrets), public.env (what deploy.sh may read)
#
# Modes: check, probe, status, logs, dashboard, record need no root; deploy does.
set -Eeuo pipefail

mode="$1"
work="$2"     # the deploy directory: where uploads arrive
shift 2
case "$work" in /*) ;; *) work="$HOME/$work" ;; esac

BIN=/opt/raindrop
DATA=/var/lib/raindrop
ETC=/etc/raindrop

say()  { printf '  %s\n' "$*" >&2; }
warn() { printf '  ! %s\n' "$*" >&2; }
die()  { printf '  ✗ %s\n' "$*" >&2; exit 1; }

# ---- What this machine is ----------------------------------------------------------------------------

detect() {
    [ "$(uname -s)" = Linux ] || die "a bare-metal server has to run Linux; this is $(uname -s)"

    OS_NAME=Linux
    if [ -r /etc/os-release ]; then OS_NAME="$(. /etc/os-release && echo "${PRETTY_NAME:-${NAME:-Linux}}")"; fi

    PM=""
    local candidate
    for candidate in apt-get dnf yum zypper pacman apk; do
        if command -v "$candidate" >/dev/null 2>&1; then PM="$candidate"; break; fi
    done
    [ -n "$PM" ] || die "no package manager this script knows (apt, dnf, yum, zypper, pacman, apk) on $OS_NAME"

    if [ -d /run/systemd/system ]; then INIT=systemd
    elif command -v rc-service >/dev/null 2>&1; then INIT=openrc
    else die "$OS_NAME runs neither systemd nor OpenRC, so the server cannot be installed as a service"
    fi

    case "$(uname -m)" in
        x86_64|amd64)  DOTNET_ARCH=x64;   LIVEKIT_ARCH=amd64 ;;
        aarch64|arm64) DOTNET_ARCH=arm64; LIVEKIT_ARCH=arm64 ;;
        armv7l|armv8l) DOTNET_ARCH=arm;   LIVEKIT_ARCH=armv7 ;;
        *) die "unsupported processor $(uname -m)" ;;
    esac
    # A 64-bit kernel can run a 32-bit system (older Raspberry Pi OS), which needs the 32-bit build.
    if [ "$DOTNET_ARCH" = arm64 ] && [ "$(getconf LONG_BIT)" = 32 ]; then DOTNET_ARCH=arm; LIVEKIT_ARCH=armv7; fi

    local libc=""
    if ls /lib/ld-musl-* >/dev/null 2>&1; then libc="musl-"; fi
    RID="linux-$libc$DOTNET_ARCH"
}

# Public settings the deploy wrote last time; readable without root.
public_value() { if [ -r "$ETC/public.env" ]; then sed -n "s/^$1=//p" "$ETC/public.env" | tail -n 1; fi; }

probe() {
    local port
    port="$(public_value RAINDROP_PORT)"
    [ -x "$BIN/ServerCli" ] || return 0
    "$BIN/ServerCli" probe "https://127.0.0.1:${port:-5001}" 2>/dev/null || true
}

running() {
    case "$INIT" in
        systemd) systemctl is-active --quiet raindrop 2>/dev/null ;;
        openrc)  pgrep -f "$BIN/ServerCli" >/dev/null 2>&1 ;;
    esac
}

mode_check() {
    detect
    command -v tar >/dev/null 2>&1 || die "tar is missing on the server"
    if [ ! -e "$ETC/server.env" ] && [ -e "$work/data/postgres" ]; then
        die "$work holds a Docker install of Raindrop. Deploy it with --mode docker, or move its data over to $DATA first: a bare-metal install here would start as a new, empty server."
    fi
    local free_kb
    free_kb="$(df -Pk /opt | awk 'NR==2 {print $4}')"
    say "$OS_NAME, $(uname -m), $PM, $INIT, $((free_kb / 1048576)) GB free"
    if [ "$free_kb" -lt 1048576 ]; then warn "less than 1 GB free"; fi

    printf 'rid=%s\n' "$RID"
    printf 'env=%s\n' "$([ -e "$ETC/server.env" ] && echo present || echo missing)"
    printf 'port=%s\n' "$(public_value RAINDROP_PORT | grep . || echo 5001)"
    printf 'running=%s\n' "$(running && echo yes || echo no)"
    printf 'deployed=%s\n' "$(sed -n 's/^sha=//p' "$BIN/.deployed" 2>/dev/null | head -n 1)"
    printf 'notifications=%s\n' "$(public_value RAINDROP_NOTIFICATIONS_ENABLED)"
    printf 'push_url=%s\n' "$(public_value RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL)"
    printf 'sudo=%s\n' "$(if [ "$(id -u)" = 0 ]; then echo root; elif sudo -n true 2>/dev/null; then echo free; else echo password; fi)"
}

# ---- Installing --------------------------------------------------------------------------------------

install_packages() {
    local packages
    case "$PM" in
        apt-get)
            export DEBIAN_FRONTEND=noninteractive
            apt-get update -q >&2
            # The ICU package is named after its version, which differs between releases.
            local icu
            icu="$(apt-cache search --names-only '^libicu[0-9]+$' | awk '{print $1}' | sort -V | tail -n 1)"
            packages="ca-certificates curl openssl libgssapi-krb5-2 ${icu:-libicu-dev} postgresql"
            apt-get install -y -q -o Dpkg::Options::=--force-confold $packages >&2 ;;
        dnf|yum) "$PM" install -y ca-certificates curl tar openssl-libs krb5-libs libicu postgresql-server >&2 ;;
        zypper)  zypper --non-interactive install ca-certificates curl tar openssl krb5 libicu postgresql-server >&2 ;;
        # -Syu, not -Sy: Arch does not support installing into a partly updated system.
        pacman)
            pacman -Q ca-certificates curl tar openssl krb5 icu postgresql >/dev/null 2>&1 \
                || pacman -Syu --needed --noconfirm ca-certificates curl tar openssl krb5 icu postgresql >&2 ;;
        apk)     apk add --no-cache bash ca-certificates curl tar openssl krb5-libs icu-libs libgcc libstdc++ postgresql >&2 ;;
    esac
}

as_user() {  # as_user <user> <command line>
    local user="$1"; shift
    (cd /tmp && su -s /bin/sh "$user" -c "$*")
}

service() {  # service <start|stop|restart|enable> <name>
    case "$INIT:$1" in
        systemd:enable) systemctl enable -q "$2" ;;
        systemd:*)      systemctl "$1" "$2" ;;
        openrc:enable)  rc-update add "$2" default >/dev/null ;;
        openrc:*)       rc-service "$2" "$1" >&2 ;;
    esac
}

setup_postgres() {
    # Debian creates a cluster on install; the others leave that to the owner.
    case "$PM" in
        dnf|yum)
            [ -s /var/lib/pgsql/data/PG_VERSION ] || postgresql-setup --initdb >&2 ;;
        pacman)
            [ -s /var/lib/postgres/data/PG_VERSION ] \
                || as_user postgres "initdb -D /var/lib/postgres/data --auth-local=peer --auth-host=scram-sha-256" >&2 ;;
        apk)
            ls /var/lib/postgresql/*/data/PG_VERSION >/dev/null 2>&1 || /etc/init.d/postgresql setup >&2 ;;
    esac
    service enable postgresql
    service start postgresql
    local i
    for i in $(seq 60); do
        as_user postgres "psql -qAtc 'select 1'" >/dev/null 2>&1 && return 0
        sleep 1
    done
    die "PostgreSQL did not start"
}

# Creates the role and database when missing, gives the role the password in server.env, and lets it in
# over loopback with that password. Nothing is ever dropped.
setup_database() {
    local password="$1" hba
    as_user postgres "psql -q -v ON_ERROR_STOP=1" >&2 <<SQL
SET password_encryption = 'scram-sha-256';
DO \$\$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'raindrop') THEN CREATE ROLE raindrop LOGIN; END IF;
END \$\$;
ALTER ROLE raindrop PASSWORD '$password';
SQL
    if [ -z "$(as_user postgres "psql -qAtc \"select 1 from pg_database where datname = 'raindrop'\"")" ]; then
        as_user postgres "createdb -O raindrop raindrop" >&2
    fi
    # Some distributions allow only 'ident' over TCP. The first matching line wins, so this goes on top.
    hba="$(as_user postgres "psql -qAtc 'show hba_file'")"
    if ! grep -q '^# Raindrop' "$hba"; then
        { printf '# Raindrop\nhost raindrop raindrop 127.0.0.1/32 scram-sha-256\n'; cat "$hba"; } > "$hba.new"
        cat "$hba.new" > "$hba"
        rm -f "$hba.new"
        as_user postgres "psql -qAtc 'select pg_reload_conf()'" >/dev/null
    fi
    DB_PORT="$(as_user postgres "psql -qAtc 'show port'")"
}

install_livekit() {
    local version="$1" tmp archive base
    if /usr/local/bin/livekit-server --version 2>/dev/null | grep -qw "$version"; then return 0; fi
    say "Downloading LiveKit $version from github.com/livekit/livekit"
    tmp="$(mktemp -d)"
    archive="livekit_${version}_linux_${LIVEKIT_ARCH}.tar.gz"
    base="https://github.com/livekit/livekit/releases/download/v$version"
    curl -fsSL -o "$tmp/$archive" "$base/$archive"
    curl -fsSL -o "$tmp/checksums.txt" "$base/checksums.txt"
    (cd "$tmp" && grep " $archive\$" checksums.txt | sha256sum -c - >&2) || die "the LiveKit download does not match its checksum"
    tar -xzf "$tmp/$archive" -C "$tmp" livekit-server
    install -m 0755 "$tmp/livekit-server" /usr/local/bin/livekit-server
    rm -rf "$tmp"
}

# env_get <name> / env_set <name> <value> [keep]: server.env is read by systemd and by sh alike, so
# values are written in double quotes. 'keep' leaves a value that is already there.
env_get() { [ -f "$ETC/server.env" ] || return 0; sed -n "s/^$1=//p" "$ETC/server.env" | tail -n 1 | sed 's/^"\(.*\)"$/\1/'; }
env_set() {
    if grep -q "^$1=" "$ETC/server.env"; then
        [ "${3:-}" = keep ] || sed -i "s#^$1=.*#$1=\"$2\"#" "$ETC/server.env"
    else
        printf '%s="%s"\n' "$1" "$2" >> "$ETC/server.env"
    fi
}
rand_hex() { head -c "$1" /dev/urandom | od -An -tx1 | tr -d ' \n'; }

write_settings() {
    local notifications="$1" push_url="$2" password secret
    [ "$push_url" != - ] || push_url=""
    install -d -m 0755 "$ETC"
    [ -f "$ETC/server.env" ] || (umask 077; : > "$ETC/server.env")
    chmod 600 "$ETC/server.env"

    password="$(env_get RAINDROP_DB_CONNECTION_STRING | sed -n 's/.*Password=\([^;]*\).*/\1/p')"
    [ -n "$password" ] || password="$(rand_hex 24)"
    [[ "$password" =~ ^[A-Za-z0-9._-]+$ ]] || die "the database password in $ETC/server.env has characters this script does not handle"
    secret="$(env_get RAINDROP_LIVEKIT_API_SECRET)"
    [ "${#secret}" -ge 32 ] || secret="$(head -c 48 /dev/urandom | base64 | tr -d '\n')"

    setup_database "$password"

    env_set HOME "$DATA" keep
    env_set RAINDROP_URLS https://0.0.0.0:5001 keep
    env_set RAINDROP_TLS_CERTIFICATE_PATH "$DATA/raindrop.pfx" keep
    env_set RAINDROP_TLS_IDENTITY_KEY_PATH "$DATA/server-identity.key" keep
    env_set RAINDROP_ATTACHMENTS_PATH "$DATA/attachments" keep
    env_set RAINDROP_DB_PROVIDER postgres keep
    env_set RAINDROP_DB_CONNECTION_STRING "Host=127.0.0.1;Port=$DB_PORT;Database=raindrop;Username=raindrop;Password=$password" keep
    env_set RAINDROP_VOICE_PROVIDER livekit keep
    env_set RAINDROP_LIVEKIT_API_URL http://127.0.0.1:7880 keep
    env_set RAINDROP_LIVEKIT_API_KEY raindrop keep
    env_set RAINDROP_LIVEKIT_API_SECRET "$secret"
    env_set RAINDROP_DASHBOARD_URL https://0.0.0.0:5002 keep
    env_set RAINDROP_DASHBOARD_CREDENTIALS_PATH "$DATA/dashboard-account.json" keep
    env_set RAINDROP_NOTIFICATIONS_ENABLED "$notifications"
    # The server refuses a variable that is set but empty.
    if [ -n "$push_url" ]; then env_set RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL "$push_url"
    else sed -i '/^RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL=/d' "$ETC/server.env"
    fi

    (umask 077; printf 'LIVEKIT_KEYS="%s: %s"\n' "$(env_get RAINDROP_LIVEKIT_API_KEY)" "$secret" > "$ETC/livekit.env")
    local port
    port="$(env_get RAINDROP_URLS | sed -n 's/.*:\([0-9]*\).*/\1/p')"
    PORT="${port:-5001}"
    printf 'RAINDROP_PORT=%s\nRAINDROP_NOTIFICATIONS_ENABLED=%s\nRAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL=%s\n' \
        "$PORT" "$notifications" "$push_url" > "$ETC/public.env"
    chmod 644 "$ETC/public.env"
}

write_services() {
    local run="--config $ETC/livekit.yaml --bind 0.0.0.0 --node-ip 127.0.0.1"
    if [ "$INIT" = systemd ]; then
        cat > /etc/systemd/system/livekit.service <<EOF
[Unit]
Description=LiveKit media server for Raindrop
After=network-online.target
Wants=network-online.target

[Service]
DynamicUser=yes
EnvironmentFile=$ETC/livekit.env
ExecStart=/usr/local/bin/livekit-server $run
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
EOF
        cat > /etc/systemd/system/raindrop.service <<EOF
[Unit]
Description=Raindrop server
After=network-online.target postgresql.service livekit.service
Wants=network-online.target postgresql.service livekit.service

[Service]
User=raindrop
EnvironmentFile=$ETC/server.env
WorkingDirectory=$BIN
ExecStart=$BIN/ServerCli
Restart=always
RestartSec=3
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
ReadWritePaths=$DATA

[Install]
WantedBy=multi-user.target
EOF
        systemctl daemon-reload
    else
        local name command args envfile needs
        for name in livekit raindrop; do
            if [ "$name" = livekit ]; then
                command=/usr/local/bin/livekit-server; args="$run"; envfile="$ETC/livekit.env"; needs="need net"
            else
                command="$BIN/ServerCli"; args=""; envfile="$ETC/server.env"; needs="need net postgresql
    use livekit"
            fi
            cat > "/etc/init.d/$name" <<EOF
#!/sbin/openrc-run
supervisor=supervise-daemon
command="$command"
command_args="$args"
command_user="raindrop"
directory="$DATA"
output_log="/var/log/$name.log"
error_log="/var/log/$name.log"
depend() {
    $needs
}
start_pre() {
    checkpath -f -o raindrop -m 0640 /var/log/$name.log
    set -a; . "$envfile"; set +a
}
EOF
            chmod 755 "/etc/init.d/$name"
        done
    fi
}

# Adds Raindrop's ports to a firewall that is already on; never turns one on.
open_firewall() {
    if command -v ufw >/dev/null 2>&1 && ufw status | grep -q '^Status: active'; then
        ufw allow "$PORT/tcp" >/dev/null
        ufw allow 7881/tcp >/dev/null
        ufw allow 7882/udp >/dev/null
        local net lan
        lan="$(ip -4 route show scope link | awk '$1 ~ /\// && $3 !~ /^(docker|br-|veth)/ {print $1; exit}')"
        for net in $lan fe80::/10; do ufw allow from "$net" to any port 5002 proto tcp >/dev/null; done
    elif command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
        local p
        for p in "$PORT/tcp" 7881/tcp 7882/udp; do firewall-cmd -q --permanent --add-port="$p"; done
        firewall-cmd -q --reload
        warn "firewalld: the dashboard's port 5002 was not opened; open it for your home network only if you need it"
    fi
}

show_logs() {
    if [ "$INIT" = systemd ]; then journalctl -u raindrop -u livekit -n 60 --no-pager >&2 || true
    else tail -n 40 /var/log/raindrop.log /var/log/livekit.log >&2 || true
    fi
}

wait_for_server() {  # prints the identity key once the server answers
    local i key
    for i in $(seq 60); do
        key="$(probe | sed -n 's/^identityKey=//p')"
        if [ -n "$key" ]; then printf '%s' "$key"; return 0; fi
        sleep 2
    done
    return 1
}

mode_deploy() {
    local sha="$1" ref="$2" proto_sha="$3" notifications="$4" push_url="$5"
    [ "$(id -u)" = 0 ] || die "installing needs root"
    case "$sha$proto_sha" in ""|*[!0-9a-f]*) die "not commit ids: '$sha' '$proto_sha'" ;; esac
    case "$notifications" in true|false) ;; *) die "notifications must be true or false, not '$notifications'" ;; esac
    case "$push_url" in -|https://*) ;; *) die "the push gateway must be an https address, not '$push_url'" ;; esac
    detect

    local tarball="$work/.incoming/native-$sha.tar.gz" stage="$BIN.new" before=""
    [ -s "$tarball" ] || die "the uploaded build ($tarball) is missing"

    rm -rf "$stage"
    mkdir -p "$stage"
    tar -xzf "$tarball" -C "$stage"
    chown -R 0:0 "$stage"
    chmod -R u=rwX,go=rX "$stage"
    [ -f "$stage/ServerCli" ] && chmod 755 "$stage/ServerCli" || die "the uploaded build has no ServerCli"

    say "Installing packages with $PM"
    install_packages
    setup_postgres

    if ! id raindrop >/dev/null 2>&1; then
        if command -v useradd >/dev/null 2>&1; then
            useradd --system --user-group --home-dir "$DATA" --shell /usr/sbin/nologin raindrop
        else
            addgroup -S raindrop && adduser -S -D -h "$DATA" -s /sbin/nologin -G raindrop raindrop
        fi
    fi
    install -d -m 0700 "$DATA"
    chown -R raindrop:raindrop "$DATA"

    install_livekit "$(cat "$stage/LIVEKIT_VERSION")"
    say "Writing the settings"
    write_settings "$notifications" "$push_url"
    install -m 0644 "$stage/livekit.yaml" "$ETC/livekit.yaml"
    write_services
    service enable livekit
    service restart livekit

    say "Checking the configuration with the new server (ServerCli check)"
    (
        set -a; . "$ETC/server.env"; set +a
        cd "$stage" && su -s /bin/sh raindrop -c './ServerCli check'
    ) >&2 || die "the new server's configuration check failed (above). The running server was left alone."

    if running; then before="$(probe | sed -n 's/^identityKey=//p')"; fi

    say "Replacing the server"
    if running; then service stop raindrop; fi
    rm -rf "$BIN.previous"
    [ ! -d "$BIN" ] || mv "$BIN" "$BIN.previous"
    mv "$stage" "$BIN"
    service enable raindrop
    service start raindrop || true

    local after=""
    after="$(wait_for_server)" || after=""
    if [ -z "$after" ] || { [ -n "$before" ] && [ "$before" != "$after" ]; }; then
        show_logs
        if [ -d "$BIN.previous" ]; then
            warn "the new server did not come up as the same server: putting the previous one back"
            service stop raindrop || true
            rm -rf "$BIN.failed"
            mv "$BIN" "$BIN.failed"
            mv "$BIN.previous" "$BIN"
            service start raindrop || true
            wait_for_server >/dev/null \
                || warn "the previous server does not answer either. If the new one changed the database, the old one refuses it: deploy a build at least as new."
        fi
        die "deploy failed"
    fi

    open_firewall
    printf 'sha=%s\nref=%s\nproto=%s\ntime=%s\n' "$sha" "$ref" "$proto_sha" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$BIN/.deployed"
    rm -f "$tarball"

    if [ ! -e "$DATA/dashboard-account.json" ]; then
        local code=""
        if [ "$INIT" = systemd ]; then
            code="$(journalctl -u raindrop --no-pager | sed -n 's/.*Dashboard setup code: \([^ ]*\).*/\1/p' | tail -n 1)"
        else
            code="$(sed -n 's/.*Dashboard setup code: \([^ ]*\).*/\1/p' /var/log/raindrop.log | tail -n 1)"
        fi
        if [ -n "$code" ]; then say "Dashboard setup code: $code (port 5002; it changes each time the server starts, until set up)"; fi
    fi
}

case "$mode" in
    check)     mode_check ;;
    deploy)    mode_deploy "$@" ;;
    probe)     detect; probe ;;
    status)    detect; if running; then echo "state=running restarts=0"; else echo "state=exited restarts=0"; fi ;;
    logs)      detect; show_logs ;;
    # deploy records the release itself, once the server answered, and prints the setup code (both need root).
    record|dashboard) ;;
    *)         die "unknown mode '$mode'" ;;
esac
