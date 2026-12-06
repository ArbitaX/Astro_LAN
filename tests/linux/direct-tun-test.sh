#!/usr/bin/env bash
# End-to-end test on Linux (run as root): two daemons in separate network namespaces, joined by a veth
# "cable", connect with invite codes only (no server), bring up TUN interfaces and ping each other.
set -euo pipefail
trap 'echo "::error title=Script error::line $LINENO: $BASH_COMMAND (exit $?)"' ERR

DAEMON="$1"
work="$(mktemp -d)"
pids=()

cleanup() {
    for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
    ip netns del alA 2>/dev/null || true
    ip netns del alB 2>/dev/null || true
}
trap cleanup EXIT

show_logs() {
    echo "----- host log -----";  cat "$work/host.log"  || true
    echo "----- guest log -----"; cat "$work/guest.log" || true
}

# Job logs need a GitHub login to read, but annotations are public: publish the log tails as annotations.
annotate() {
    local title="$1" file="$2" body
    [ -f "$file" ] || return 0
    body="$(tail -n 40 "$file" | cut -c1-220 | sed 's/%/%25/g; s/\r/%0D/g' | sed -z 's/\n/%0A/g')"
    echo "::error title=$title::$body"
}

fail() {
    echo "::error title=Test failure::$1"
    annotate "host log" "$work/host.log"
    annotate "guest log" "$work/guest.log"
    show_logs
    exit 1
}

wait_for() {
    local file="$1" pattern="$2"
    for _ in $(seq 1 60); do
        if grep -q -- "$pattern" "$file" 2>/dev/null; then return 0; fi
        sleep 1
    done
    fail "timed out waiting for '$pattern' in $(basename "$file")"
}

# Two "computers" on one virtual LAN cable.
ip netns add alA
ip netns add alB
ip link add vethA type veth peer name vethB
ip link set vethA netns alA
ip link set vethB netns alB
ip -n alA addr add 192.168.77.1/24 dev vethA
ip -n alB addr add 192.168.77.2/24 dev vethB
for ns in alA alB; do ip -n "$ns" link set lo up; done
ip -n alA link set vethA up
ip -n alB link set vethB up

# Host: creates the invite. stdin is a FIFO held open so we can send PEER| and CHAT| commands later.
mkfifo "$work/host.in" "$work/guest.in"
mkdir -p "$work/a" "$work/b"
ip netns exec alA "$DAEMON" --direct --network linuxtest --peer-id 1001 --nickname Host \
    --identity "$work/a/id.json" --trust-store "$work/a/trust.json" --tun-ip auto < "$work/host.in" > "$work/host.log" 2>&1 &
pids+=($!)
exec 3> "$work/host.in"
wait_for "$work/host.log" '^Invite code: '
host_code="$(grep -m1 '^Invite code: ' "$work/host.log" | cut -d' ' -f3)"

# Guest: joins from the host's code and prints its own reply code.
ip netns exec alB "$DAEMON" --invite "$host_code" --peer-id 2002 --nickname Guest \
    --identity "$work/b/id.json" --trust-store "$work/b/trust.json" --tun-ip auto < "$work/guest.in" > "$work/guest.log" 2>&1 &
pids+=($!)
exec 4> "$work/guest.in"
wait_for "$work/guest.log" '^Invite code: '
guest_code="$(grep -m1 '^Invite code: ' "$work/guest.log" | cut -d' ' -f3)"

echo "PEER|$guest_code" >&3

wait_for "$work/host.log"  'Virtual network is active'
wait_for "$work/guest.log" 'Virtual network is active'
wait_for "$work/host.log"  'Secure UDP peer session established'
wait_for "$work/guest.log" 'Secure UDP peer session established'
wait_for "$work/host.log"  'is reachable at virtual address'
wait_for "$work/guest.log" 'is reachable at virtual address'

guest_ip="$(grep -m1 'is reachable at virtual address' "$work/host.log" | sed -E 's/.*virtual address ([0-9.]+)\..*/\1/')"
host_ip="$(grep -m1 'is reachable at virtual address' "$work/guest.log" | sed -E 's/.*virtual address ([0-9.]+)\..*/\1/')"
echo "Host sees guest at $guest_ip; guest sees host at $host_ip"
ip -n alA addr show
if ! ip netns exec alA ping -c 3 -W 2 "$guest_ip"; then fail "host cannot ping guest $guest_ip"; fi
if ! ip netns exec alB ping -c 3 -W 2 "$host_ip";  then fail "guest cannot ping host $host_ip"; fi

# Encrypted chat over the direct session.
echo "CHAT|$(printf 'Host\nhello from linux' | base64 -w0)" >&3
wait_for "$work/guest.log" '^Chat message: 1001|'

# The private identity key must be readable by its owner only.
identity_file="$work/a/id.json"
[ -f "$identity_file" ] || fail "identity file $identity_file was not created"
if cmp -s "$work/a/id.json" "$work/b/id.json"; then fail "both daemons share one identity key"; fi
echo "Identity file: $identity_file"
mode="$(stat -c %a "$identity_file")"
if [ "$mode" != "600" ]; then fail "identity file mode is $mode, expected 600"; fi

show_logs
echo "PASS: invite codes, TUN, ping both ways, chat, identity file permissions"
