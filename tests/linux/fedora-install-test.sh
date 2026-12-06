#!/usr/bin/env bash
# Runs inside a Fedora container (Bazzite is built on Fedora): installs the per-user tarball, checks the menu
# entry and the network capability, then starts the app on a virtual display.
set -euo pipefail
trap 'echo "::error title=Fedora test::line $LINENO: $BASH_COMMAND (exit $?)"' ERR

tarball="$1"
dnf -y -q install tar gzip libcap xorg-x11-server-Xvfb xorg-x11-xauth util-linux which fontconfig \
    libX11 libICE libSM libXcursor libXrandr libXi openssl-libs desktop-file-utils > /dev/null

work="$(mktemp -d)"
tar -xzf "$tarball" -C "$work"
cd "$work"/astrolan_*_linux-x64
./install.sh

data="$HOME/.local/share"
test -x "$data/astrolan/astrolan"
test -L "$HOME/.local/bin/astrolan"
desktop-file-validate "$data/applications/astrolan.desktop"
getcap "$data/astrolan/daemon/AstroLan.Daemon" | tee /dev/stderr | grep -q cap_net_admin

set +e
timeout 20 xvfb-run -a "$HOME/.local/bin/astrolan" > "$work/app.log" 2>&1
code=$?
set -e
cat "$work/app.log"
if [ "$code" != 124 ]; then
    body="$(tail -n 30 "$work/app.log" | cut -c1-220 | sed 's/%/%25/g' | tr -d '\r' | sed -z 's/\n/%0A/g')"
    echo "::error title=Fedora app start (exit $code)::$body"
    exit 1
fi

./uninstall.sh
test ! -e "$data/astrolan"
echo "PASS: Fedora per-user install, capability, desktop entry, app start, uninstall"
