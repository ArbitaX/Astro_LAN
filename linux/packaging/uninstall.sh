#!/usr/bin/env bash
# Removes a per-user Astro LAN installation made by install.sh. Settings and keys in
# ~/.local/share/AstroLan are kept; delete that folder too for a full reset.
set -euo pipefail

data="${XDG_DATA_HOME:-$HOME/.local/share}"
rm -rf "$data/astrolan"
rm -f "$HOME/.local/bin/astrolan" "$data/applications/astrolan.desktop" "$data/applications/astrolan-local.desktop" "$data/icons/hicolor/512x512/apps/astrolan.png"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q "$data/applications" || true
echo "Astro LAN was removed. Your settings remain in $data/AstroLan."
