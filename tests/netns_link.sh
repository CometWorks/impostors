#!/usr/bin/env bash
# Runs COMMAND in a network namespace of its own inside an unprivileged user namespace, so a test
# can shape the traffic between the Gateway and the client on lo with netem (tests/cluster_chunks.py,
# IMP_LINK) without touching the host's network. Needs no sudo. Internet, which Magnetar and Pulsar
# need for their hubs, goes through uplink.py: a CONNECT proxy in the host's network on a Unix
# socket, and a relay to it on 127.0.0.1:3128 inside.
#
#   tests/netns_link.sh STATE_DIR -- COMMAND...
#
# Everything left in the namespace when COMMAND ends is killed.
set -euo pipefail
export PATH="$PATH:/usr/sbin:/sbin"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [[ "${IMP_NETNS_STAGE:-}" != inner ]]; then
    mkdir -p "$1"
    rm -f "$1/uplink.sock"
    python3 "$here/uplink.py" proxy "$1/uplink.sock" </dev/null >"$1/uplink.log" 2>&1 &
    proxy=$!
    trap 'kill "$proxy" 2>/dev/null || true' EXIT
    env IMP_NETNS_STAGE=inner unshare --user --map-root-user --net --mount --fork -- bash "$0" "$@"
    exit $?
fi

state="$1"
shift 2  # STATE_DIR --
ip link set lo up
ns=$(readlink /proc/self/ns/net)
sweep() {
    local pid
    for pid in /proc/[0-9]*; do
        pid=${pid#/proc/}
        [[ $pid == "$$" || $pid == "$PPID" ]] && continue
        [[ $(readlink "/proc/$pid/ns/net" 2>/dev/null) == "$ns" ]] && kill -9 "$pid" 2>/dev/null
    done
    return 0
}
trap sweep EXIT

for _ in $(seq 1 50); do [[ -S "$state/uplink.sock" ]] && break; sleep 0.1; done
python3 "$here/uplink.py" relay 3128 "$state/uplink.sock" </dev/null >/dev/null 2>&1 &
disown
export HTTPS_PROXY=http://127.0.0.1:3128 HTTP_PROXY=http://127.0.0.1:3128
export https_proxy=$HTTPS_PROXY http_proxy=$HTTP_PROXY
export NO_PROXY=localhost,127.0.0.1 no_proxy=localhost,127.0.0.1
for _ in $(seq 1 50); do (exec 3<>/dev/tcp/127.0.0.1/3128) 2>/dev/null && break; sleep 0.1; done
"$@"
