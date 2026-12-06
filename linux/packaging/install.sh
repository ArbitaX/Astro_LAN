#!/usr/bin/env bash
# Installs Astro LAN for the current user, without touching the system image. Made for immutable
# distributions such as Bazzite / Fedora Atomic (works on any x64 Linux): no rpm-ostree, no reboot.
#   - app in ~/.local/share/astrolan, `astrolan` command in ~/.local/bin
#   - menu entry and icon for GNOME/KDE
#   - asks once for your password to let the network component create the virtual network (CAP_NET_ADMIN)
set -euo pipefail

src="$(cd "$(dirname "$0")" && pwd)"
data="${XDG_DATA_HOME:-$HOME/.local/share}"
dest="$data/astrolan"
bin="$HOME/.local/bin"
apps="$data/applications"
icons="$data/icons/hicolor/512x512/apps"

echo "Installing Astro LAN into $dest"
rm -rf "$dest"
mkdir -p "$dest" "$bin" "$apps" "$icons"
cp -a "$src/app/." "$dest/"
chmod +x "$dest/astrolan" "$dest/daemon/AstroLan.Daemon"
ln -sf "$dest/astrolan" "$bin/astrolan"
install -m 644 "$src/astrolan.png" "$icons/astrolan.png"
sed "s|^Exec=.*|Exec=\"$dest/astrolan\"|" "$src/astrolan.desktop" > "$apps/astrolan.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q "$apps" || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q -t "$data/icons/hicolor" || true

daemon="$dest/daemon/AstroLan.Daemon"
setcap_bin="$(command -v setcap || echo /usr/sbin/setcap)"
granted=0
echo "Granting the virtual network permission (CAP_NET_ADMIN) to $daemon"
if [ "$(id -u)" = 0 ]; then
    "$setcap_bin" cap_net_admin+ep "$daemon" && granted=1
elif command -v pkexec >/dev/null 2>&1 && [ -n "${DISPLAY:-}${WAYLAND_DISPLAY:-}" ]; then
    pkexec "$setcap_bin" cap_net_admin+ep "$daemon" && granted=1
elif command -v sudo >/dev/null 2>&1; then
    sudo "$setcap_bin" cap_net_admin+ep "$daemon" && granted=1
fi
if [ "$granted" != 1 ]; then
    echo "Note: the permission was not granted. Chat and invite codes work; for the virtual network run:"
    echo "  sudo setcap cap_net_admin+ep \"$daemon\""
fi

case ":$PATH:" in
    *":$bin:"*) ;;
    *) echo "Tip: add $bin to PATH to start Astro LAN with the 'astrolan' command." ;;
esac
echo "Done. Start Astro LAN from the app menu or run: astrolan"
