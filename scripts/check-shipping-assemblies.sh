#!/usr/bin/env bash
set -euo pipefail

if [[ $# -eq 0 ]]; then
  echo "Usage: $0 <package-or-directory> [...]" >&2
  exit 2
fi

failed=0
for artifact in "$@"; do
  if [[ ! -e "$artifact" ]]; then
    echo "Shipping assembly check input is missing: $artifact" >&2
    failed=1
    continue
  fi

  if [[ -d "$artifact" ]]; then
    match="$(find "$artifact" -iname '*Avalonia.Diagnostics*' -print -quit)"
  elif [[ "$artifact" == *.apk || "$artifact" == *.aab || "$artifact" == *.zip ]]; then
    match="$(unzip -Z1 "$artifact" | grep -i -m1 'Avalonia\.Diagnostics' || true)"
  else
    match=""
    if [[ "$(basename "$artifact")" == *Avalonia.Diagnostics* ]]; then
      match="$artifact"
    fi
  fi

  if [[ -n "$match" ]]; then
    echo "Shipping package contains Avalonia developer diagnostics: $artifact ($match)" >&2
    failed=1
  else
    echo "Shipping assembly policy passed: $artifact"
  fi
done

exit "$failed"
