#!/usr/bin/env bash
# Prints the CHANGELOG.md section of a version: the lines under "## <version>" up to the next "## " heading.
# Usage: .github/scripts/release-notes.sh 0.1.6 > release-notes.md
set -euo pipefail
version="${1:?version, e.g. 0.1.6}"
root="$(cd "$(dirname "$0")/../.." && pwd)"
notes="$(awk -v heading="## $version" '
    { sub(/\r$/, "") }
    $0 == heading { found = 1; next }
    found && /^## / { exit }
    found { print }
' "$root/CHANGELOG.md")"
if [ -z "$(printf '%s' "$notes" | tr -d '[:space:]')" ]; then
    echo "::error::CHANGELOG.md has no section \"## $version\". Rename \"## Unreleased\" to \"## $version\" before pushing the tag." >&2
    exit 1
fi
printf '%s\n' "$notes"
