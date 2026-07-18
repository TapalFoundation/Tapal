#!/usr/bin/env bash
set -euo pipefail

failed=0

while IFS= read -r file; do
  if grep -n '[[:blank:]]$' "$file" >/tmp/tapal-format-grep 2>/dev/null; then
    echo "Trailing whitespace: $file"
    cat /tmp/tapal-format-grep
    failed=1
  fi

  if grep -n $'\r' "$file" >/tmp/tapal-format-grep 2>/dev/null; then
    echo "CRLF line ending: $file"
    cat /tmp/tapal-format-grep
    failed=1
  fi

  if [ -s "$file" ]; then
    last_byte="$(tail -c 1 "$file" | od -An -t x1 | tr -d '[:space:]')"
    if [ "$last_byte" != "0a" ]; then
      echo "Missing final newline: $file"
      failed=1
    fi
  fi
done < <(
  find . \
    \( -name "sent_email_categorization.json" \
       -o -name "delete_empty_ids.json" \
       -o -name "delete_newsletter_ids.json" \
       -o -path "./contracts/tapal-server.openapi.json" \
       -o -path "./artifacts/*" \
       -o -path "*/bin/*" \
       -o -path "*/obj/*" \) -prune \
    -o -type f \
    \( -name "*.cs" \
       -o -name "*.axaml" \
       -o -name "*.csproj" \
       -o -name "*.props" \
       -o -name "*.json" \
       -o -name "*.md" \
       -o -name "*.yml" \
       -o -name "*.sh" \) \
    -print
)

rm -f /tmp/tapal-format-grep
exit "$failed"
