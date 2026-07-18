#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -ne 1 ]; then
  echo "Usage: $0 <destination-directory>" >&2
  exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
destination="$1"
mkdir -p "$destination"
destination="$(cd "$destination" && pwd)"

case "$destination/" in
  "$root/"*)
    echo "Destination must be outside the Tapal working tree: $destination" >&2
    exit 2
    ;;
esac

shopt -s nullglob dotglob
destination_entries=("$destination"/*)
shopt -u nullglob dotglob

if [ "${#destination_entries[@]}" -gt 0 ]; then
  echo "Destination must be empty: $destination" >&2
  exit 2
fi

export COPYFILE_DISABLE=1

cd "$root"
tar \
  --exclude="./.git" \
  --exclude="*/.git" \
  --exclude="./.mcp.json" \
  --exclude="./.codex" \
  --exclude="./.claude" \
  --exclude="./sent_email_categorization.json" \
  --exclude="./delete_empty_ids.json" \
  --exclude="./delete_newsletter_ids.json" \
  --exclude="./artifacts" \
  --exclude="./TestResults" \
  --exclude="./apple-mail-mcp/node_modules" \
  --exclude="./apple-mail-mcp/coverage" \
  --exclude="*/bin" \
  --exclude="*/obj" \
  --exclude="*/dist" \
  --exclude="*.eml" \
  --exclude="*.emlx" \
  --exclude="*.mbox" \
  --exclude=".DS_Store" \
  -cf - . | tar -xf - -C "$destination"

bash "$destination/scripts/check-public-tree.sh" "$destination"
bash "$destination/scripts/check-sensitive-content.sh" "$destination"
echo "Public source tree exported to: $destination"
