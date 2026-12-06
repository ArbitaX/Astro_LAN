#!/usr/bin/env bash
# Builds astrolan_<version>_linux-x64.tar.gz: a self-contained per-user installer for immutable
# distributions (Bazzite, Fedora Silverblue/Kinoite, SteamOS) and any other x64 Linux.
# Usage: linux/packaging/build-tarball.sh <version> [output-dir]
set -euo pipefail

version="${1:?version, e.g. 0.1.2}"
out="${2:-$PWD}"
root="$(cd "$(dirname "$0")/../.." && pwd)"
name="astrolan_${version}_linux-x64"
stage="$(mktemp -d)/$name"
app="$stage/app"

common=(-c Release -r linux-x64 --self-contained true -p:Version="$version" -p:InvariantGlobalization=true)
dotnet publish "$root/linux/AstroLan.Linux.UI/AstroLan.Linux.UI.csproj" "${common[@]}" -o "$app"
rm -rf "$app/daemon"
dotnet publish "$root/src/AstroLan.Daemon/AstroLan.Daemon.csproj" "${common[@]}" -o "$app/daemon"
rm -f "$app"/*.pdb "$app"/daemon/*.pdb

install -m 755 "$root/linux/packaging/install.sh" "$stage/install.sh"
install -m 755 "$root/linux/packaging/uninstall.sh" "$stage/uninstall.sh"
install -m 644 "$root/linux/packaging/astrolan.desktop" "$stage/astrolan.desktop"
install -m 644 "$root/src/AstroLan.UI/Assets/astro-symbol.png" "$stage/astrolan.png"
cat > "$stage/README.txt" <<'EOF'
Astro LAN for Linux (x64): Bazzite, Fedora Atomic, SteamOS, and any other distribution.

Install:    ./install.sh      (no root, no reboot; asks once for your password for the virtual network)
Uninstall:  ./uninstall.sh
EOF

mkdir -p "$out"
tar -C "$(dirname "$stage")" -czf "$out/$name.tar.gz" "$name"
echo "Built $out/$name.tar.gz"
