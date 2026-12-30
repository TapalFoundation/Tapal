#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 3 ]]; then
  echo "Usage: $0 PACKAGE_CONTENT_DIRECTORY PREPARED_PHASE_RECEIPT RUNTIME_IDENTIFIER" >&2
  exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
package_content="$1"
phase_receipt="$2"
phase_rid="$3"

if [[ ! -d "$package_content" || -L "$package_content" ]]; then
  echo "Package notice directory is missing or is a symlink: $package_content" >&2
  exit 2
fi

third_party_directory="$package_content/THIRD_PARTY_NOTICES"
if [[ ! -d "$third_party_directory" || -L "$third_party_directory" ]]; then
  echo "Package third-party notice directory is missing or is a symlink: $third_party_directory" >&2
  exit 2
fi

for notice in \
  LICENSE \
  NOTICE \
  THIRD_PARTY_NOTICES/SQLCipher.txt \
  THIRD_PARTY_NOTICES/BouncyCastle.Cryptography-LICENSE.md \
  THIRD_PARTY_NOTICES/Inter-OFL.txt \
  THIRD_PARTY_NOTICES/SkiaSharp-LICENSE.txt \
  THIRD_PARTY_NOTICES/SkiaSharp-THIRD-PARTY-NOTICES.txt; do
  packaged_notice="$package_content/$notice"
  if [[ ! -f "$packaged_notice" || -L "$packaged_notice" ]] ||
     ! cmp -s "$root/$notice" "$packaged_notice"; then
    echo "Package is missing an exact regular copy of $notice: $packaged_notice" >&2
    exit 2
  fi
done

# The sole evaluated UI inventory and original pre-producer source captures
# come from the same settled owned SDK phase, selected by the original facade.
bash "$root/scripts/bootstrap-owned-sdk.sh" phase-output \
  "$phase_receipt" desktop application-notices --expect output:directory \
  --require-property Configuration=Release --require-property "RuntimeIdentifier=$phase_rid" \
  --require-property SelfContained=true --application-notices-package "$package_content" >/dev/null
