#!/usr/bin/env bash
# Builds astrolan_<version>_amd64.deb: self-contained app in /opt/astrolan, `astrolan` command,
# desktop menu entry and icon. postinst grants CAP_NET_ADMIN to the daemon so TUN works without root.
# Usage: linux/packaging/build-deb.sh <version> [output-dir]
set -euo pipefail

version="${1:?version, e.g. 0.1.2}"
out="${2:-$PWD}"
root="$(cd "$(dirname "$0")/../.." && pwd)"
stage="$(mktemp -d)/astrolan_${version}_amd64"
app="$stage/opt/astrolan"

# Invariant globalization: no libicu dependency (the app ships its own translations).
common=(-c Release -r linux-x64 --self-contained true -p:Version="$version" -p:InvariantGlobalization=true)
dotnet publish "$root/linux/AstroLan.Linux.UI/AstroLan.Linux.UI.csproj" "${common[@]}" -o "$app"
rm -rf "$app/daemon"
dotnet publish "$root/src/AstroLan.Daemon/AstroLan.Daemon.csproj" "${common[@]}" -o "$app/daemon"
rm -f "$app"/*.pdb "$app"/daemon/*.pdb

install -d "$stage/usr/bin" "$stage/usr/share/applications" "$stage/usr/share/icons/hicolor/512x512/apps" "$stage/DEBIAN"
ln -s /opt/astrolan/astrolan "$stage/usr/bin/astrolan"
install -m 644 "$root/src/AstroLan.UI/Assets/astro-symbol.png" "$stage/usr/share/icons/hicolor/512x512/apps/astrolan.png"
install -m 644 "$root/linux/packaging/astrolan.desktop" "$stage/usr/share/applications/astrolan.desktop"
install -m 755 "$root/linux/packaging/postinst" "$stage/DEBIAN/postinst"

size_kb="$(du -sk "$stage/opt" | cut -f1)"
cat > "$stage/DEBIAN/control" <<EOF
Package: astrolan
Version: $version
Section: net
Priority: optional
Architecture: amd64
Installed-Size: $size_kb
Depends: libc6, libstdc++6, libssl3 | libssl1.1, libfontconfig1, libx11-6, libice6, libsm6, libcap2-bin
Maintainer: Astro LAN <noreply@github.com>
Homepage: https://github.com/ArbitaX/Astro_LAN
Description: Private virtual LAN for playing games with friends
 Astro LAN connects friends over an encrypted peer-to-peer network, through a
 room on a signaling server or with invite codes and no server at all, and
 creates a virtual network interface so LAN games see each other.
EOF

mkdir -p "$out"
dpkg-deb --build --root-owner-group "$stage" "$out/astrolan_${version}_amd64.deb"
echo "Built $out/astrolan_${version}_amd64.deb"
