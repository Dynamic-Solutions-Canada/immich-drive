#!/usr/bin/env bash
# Run the fake Immich server (and, for the Store screenshots, its HTTPS proxy) on this machine and carry
# it into a windows-build-tools test VM through an SSH reverse tunnel. The guest then reaches the fake
# at its own http://127.0.0.1:2283, and the proxy at https://<server name> through 127.0.0.1:443.
# Nothing is published beyond this machine's loopback, and nothing changes on the Proxmox server.
# From the repo root, with a VM taken (app_test_use win10 or win11, app_test_lock) and started
# (vm/remote.sh session-start win10|win11):
#
#   tests/fake-immich/vm-link.sh up win10                      # the synthetic library, plain http
#   tests/fake-immich/vm-link.sh up win11 --https --sample de-DE   # the sample library in de-DE, behind the proxy
#   tests/fake-immich/vm-link.sh forward win11                 # reopen the tunnel after a guest restart
#   tests/fake-immich/vm-link.sh names win11                   # throwaway sessions only: hosts entries + proxy root
#   tests/fake-immich/vm-link.sh down win11
#
# The tunnel is an SSH session into the guest (Windows OpenSSH allows reverse forwards on its loopback),
# so it ends when the guest restarts; `forward` opens it again. `up` with another --sample locale
# recreates the fake with that language's names. `names` writes the guest's hosts file and trusts
# Caddy's root certificate, so run it only in a throwaway session (vm/remote.sh session-start, or
# capture-locales.sh), whose rollback removes both.
#
# Environment: WINDOWS_BUILD_TOOLS (default: a sibling of this repo) for the app-test helpers.
set -euo pipefail

repo="$(git rev-parse --show-toplevel)"
here="$repo/tests/fake-immich"
tools="${WINDOWS_BUILD_TOOLS:-$(dirname "$repo")/windows-build-tools}"
state="${XDG_CACHE_HOME:-$HOME/.cache}/immich-drive"
caddyfile="$repo/.artifacts/fake-immich/Caddyfile"
HTTPS=0
SAMPLE=

# shellcheck source=/dev/null
source "$tools/vm/app-test/app-test.sh"

# Every listing language's server name, from the capture sample data, once each.
server_names() {
    python3 -I - "$repo/store-assets/capture/sample-data.json" <<'EOF'
import json, sys
names = []
for record in json.load(open(sys.argv[1], encoding="utf-8"))["locales"].values():
    if isinstance(record, dict) and record.get("server") and record["server"] not in names:
        names.append(record["server"])
print(" ".join(names))
EOF
}

# Write the proxy's Caddyfile: one site for every server name, with Caddy's own internal CA.
write_caddyfile() {
    mkdir -p "$(dirname "$caddyfile")"
    {
        echo '{'
        echo '	admin off'
        echo '	skip_install_trust'
        echo '}'
        echo "$(server_names | sed 's/ /, /g') {"
        # Caddy's internal certificates last 12 hours by default, but a capture session pins the
        # guest's clock to a later day (D-125), where a 12-hour certificate has already expired and
        # the app reports it cannot reach the server. Six days stays inside the internal CA's 7-day
        # intermediate certificate.
        echo '	tls {'
        echo '		issuer internal {'
        echo '			lifetime 6d'
        echo '		}'
        echo '	}'
        echo '	reverse_proxy fake-immich:2283'
        echo '}'
    } > "$caddyfile"
}

# The compose files for this run: the fake, the sample library when asked for, the proxy when asked for.
compose() {
    local files=(-f "$here/compose.yml")
    [[ -n "$SAMPLE" ]] && files+=(-f "$here/compose.sample.yml")
    (( HTTPS )) && files+=(-f "$here/compose.proxy.yml")
    SAMPLE_LOCALE="${SAMPLE:-en-US}" docker compose "${files[@]}" "$@"
}

proxy_running() {
    [[ "$(docker inspect -f '{{.State.Running}}' fake-immich-proxy 2>/dev/null || true)" == true ]]
}

# Open the reverse tunnel into the guest, replacing one a guest restart has left dead.
cmd_forward() {
    local socket="$state/link-$APP_TEST_VM.sock" forwards=(-R 127.0.0.1:2283:127.0.0.1:2283)
    mkdir -p "$state"
    if ssh -S "$socket" -O check placeholder >/dev/null 2>&1; then
        ssh -S "$socket" -O exit placeholder >/dev/null 2>&1 || true
    fi
    rm -f "$socket"
    if proxy_running; then
        forwards+=(-R 127.0.0.1:443:127.0.0.1:8443)
    fi
    ssh -f -N -M -S "$socket" "${APP_TEST_OPTS[@]}" -p "$APP_TEST_PORT" \
        -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ServerAliveCountMax=2 \
        "${forwards[@]}" "$APP_TEST_USER@127.0.0.1"
    echo "vm-link: $APP_TEST_VM reaches the fake at http://127.0.0.1:2283$(proxy_running && echo ' and the proxy at https://<server name>')"
}

cmd_up() {
    if (( HTTPS )); then
        write_caddyfile
    fi
    compose up -d --wait
    cmd_forward
}

# Throwaway sessions only: point every server name at the guest's loopback and trust Caddy's root.
cmd_names() {
    local root names line
    proxy_running || { echo "vm-link: start the proxy first (up ... --https)" >&2; exit 1; }
    root="$(mktemp --suffix=.crt)"
    # Caddy creates its internal CA when it first provisions the sites; wait for the root to exist.
    for _ in $(seq 1 30); do
        # docker cp cannot read a tmpfs mount, so read it through the container.
        docker exec fake-immich-proxy cat /data/caddy/pki/authorities/local/root.crt > "$root" 2>/dev/null && [[ -s "$root" ]] && break
        sleep 1
    done
    [[ -s "$root" ]] || { echo "vm-link: the proxy's root certificate did not appear" >&2; exit 1; }
    _app_test_copy "$root" 'C:/OEM/fake-immich-root.crt'
    rm -f "$root"
    app_test_ssh 'certutil -addstore -f Root C:\OEM\fake-immich-root.crt' | tr -d '\r' | tail -1
    names="$(server_names)"
    line="127.0.0.1 $names # fake-immich"
    app_test_ssh "findstr /c:\"# fake-immich\" C:\\Windows\\System32\\drivers\\etc\\hosts >nul || echo $line>>C:\\Windows\\System32\\drivers\\etc\\hosts"
    echo "vm-link: $APP_TEST_VM resolves $names to 127.0.0.1 and trusts the proxy's root"
}

cmd_down() {
    local socket="$state/link-$APP_TEST_VM.sock"
    ssh -S "$socket" -O exit placeholder >/dev/null 2>&1 || true
    rm -f "$socket"
    HTTPS=1 SAMPLE=en-US
    compose down
}

main() {
    local command="${1:-}" vm="${2:-}"
    [[ "$vm" == win10 || "$vm" == win11 ]] || { echo "usage: vm-link.sh up|forward|names|down win10|win11 [--https] [--sample <locale>]" >&2; exit 2; }
    shift 2
    while (( $# )); do
        case "$1" in
            --https) HTTPS=1; shift ;;
            --sample) SAMPLE="$2"; shift 2 ;;
            *) echo "vm-link.sh: unknown option $1" >&2; exit 2 ;;
        esac
    done
    app_test_use "$vm"
    case "$command" in
        up) cmd_up ;;
        forward) cmd_forward ;;
        names) cmd_names ;;
        down) cmd_down ;;
        *) echo "usage: vm-link.sh up|forward|names|down win10|win11 [--https] [--sample <locale>]" >&2; exit 2 ;;
    esac
}

main "$@"
