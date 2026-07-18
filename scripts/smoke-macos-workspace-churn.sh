#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app_path="${1:-$root/artifacts/alpha/osx-arm64/Tapal.app}"
cycles="${TAPAL_SMOKE_WORKSPACE_CYCLES:-10}"

if [[ ! "$cycles" =~ ^[1-9][0-9]*$ ]] || (( cycles > 16 )); then
  echo "TAPAL_SMOKE_WORKSPACE_CYCLES must be an integer from 1 through 16." >&2
  exit 2
fi

sequence=""
for ((cycle = 1; cycle <= cycles; cycle++)); do
  if [[ -n "$sequence" ]]; then
    sequence+=","
  fi
  sequence+="mail,calendar,contacts,tasks,files,assistant"
done

TAPAL_SMOKE_SEED_MAILBOX=1 \
TAPAL_SMOKE_WORKSPACE_SEQUENCE="$sequence" \
  bash "$root/scripts/smoke-macos-packaged-ui.sh" "$app_path"
