#!/usr/bin/env bash
set -euo pipefail

failed=0
format_matches="$(mktemp "${TMPDIR:-/tmp}/tapal-format-grep.XXXXXX")"
format_files=""
trap 'rm -f "$format_matches"; if [[ -n "$format_files" ]]; then rm -f "$format_files"; fi' EXIT
format_files="$(mktemp "${TMPDIR:-/tmp}/tapal-format-files.XXXXXX")"

if ! find . \
    \( -name "sent_email_categorization.json" \
       -o -name "delete_empty_ids.json" \
       -o -name "delete_newsletter_ids.json" \
       -o -path "./contracts/tapal-server.openapi.json" \
       -o -path "./THIRD_PARTY_NOTICES/*" \
       -o -path "./artifacts/*" \
       -o -path "*/bin/*" \
       -o -path "*/obj/*" \
       -o \( -type d \
             \( -name ".git" \
                -o -name ".local" \
                -o -name "Library" \
                -o -name "TestResults" \
                -o -name ".vs" \
                -o -name ".vscode" \
                -o -name ".idea" \
                -o -name ".codex" \
                -o -name ".claude" \) \) \) -prune \
    -o -type f \
    \( -name "*.cs" \
       -o -name "*.axaml" \
       -o -name "*.csproj" \
       -o -name "*.props" \
       -o -name "*.json" \
       -o -name "*.md" \
       -o -name "*.yml" \
       -o -name "*.sh" \) \
    -print0 >"$format_files"; then
  echo "Could not enumerate all files for the format check." >&2
  exit 1
fi

while IFS= read -r -d '' file; do
  if grep -n '[[:blank:]]$' "$file" >"$format_matches" 2>/dev/null; then
    echo "Trailing whitespace: $file"
    cat "$format_matches"
    failed=1
  else
    grep_status=$?
    if [ "$grep_status" -ne 1 ]; then
      echo "Could not check trailing whitespace: $file" >&2
      failed=1
    fi
  fi

  if grep -n $'\r' "$file" >"$format_matches" 2>/dev/null; then
    echo "CRLF line ending: $file"
    cat "$format_matches"
    failed=1
  else
    grep_status=$?
    if [ "$grep_status" -ne 1 ]; then
      echo "Could not check CRLF line endings: $file" >&2
      failed=1
    fi
  fi

  if [ -s "$file" ]; then
    if ! last_byte="$(tail -c 1 "$file" | od -An -t x1 | tr -d '[:space:]')"; then
      echo "Could not read final byte: $file" >&2
      failed=1
      continue
    fi
    if [ "$last_byte" != "0a" ]; then
      echo "Missing final newline: $file"
      failed=1
    fi
  fi
done <"$format_files"

exit "$failed"
