#!/usr/bin/env bash
# The .deb grants CAP_NET_ADMIN to the daemon so users do not need root. Check that an unprivileged user
# can then create the TUN interface. Needs sudo only for setcap and cleanup.
set -euo pipefail
trap 'echo "::error title=Script error::line $LINENO: $BASH_COMMAND (exit $?)"' ERR

DAEMON="$1"
work="$(mktemp -d)"
sudo setcap cap_net_admin+ep "$DAEMON"
getcap "$DAEMON"

mkfifo "$work/in"
HOME="$work" "$DAEMON" --direct --network captest --peer-id 4242 --nickname Cap --tun-ip auto \
    < "$work/in" > "$work/log" 2>&1 &
pid=$!
exec 3> "$work/in"

ok=0
for _ in $(seq 1 30); do
    if grep -q 'Virtual network is active' "$work/log"; then ok=1; break; fi
    if ! kill -0 "$pid" 2>/dev/null; then break; fi
    sleep 1
done
ip addr show | grep -A3 astrolan || true
kill "$pid" 2>/dev/null || true
cat "$work/log"
sudo setcap -r "$DAEMON" || true

if [ "$ok" != 1 ]; then
    body="$(tail -n 40 "$work/log" | cut -c1-220 | sed 's/%/%25/g; s/\r/%0D/g' | sed -z 's/\n/%0A/g')"
    echo "::error title=setcap daemon log::$body"
    echo "FAIL: unprivileged daemon could not create the TUN interface"
    exit 1
fi
echo "PASS: TUN works without root when the daemon has CAP_NET_ADMIN"
