#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
status="$root/docs/production-readiness-status.json"
public_summary="$root/docs/release/public-readiness-status.md"
repository_structure="$root/docs/architecture/repository-structure.md"
provider_matrix="$root/docs/release/provider-action-certification.json"
theme_report="$root/docs/release/theme-token-contrast-report.md"

fail() {
  echo "Canonical public product status check failed: $*" >&2
  exit 1
}

for file in "$status" "$public_summary" "$repository_structure" "$provider_matrix" "$theme_report"; do
  [[ -f "$file" ]] || fail "missing $file"
done

grep -q 'active development; not production-ready' "$public_summary" ||
  fail "public maturity statement is missing"
grep -q 'same high-level organization as the' "$repository_structure" ||
  fail "repository architecture comparison is missing"
grep -q 'Domain references only the selected' "$repository_structure" ||
  fail "Domain dependency rule is missing"
grep -q 'Application references only Domain' "$repository_structure" ||
  fail "Application dependency rule is missing"
grep -q 'ISingleViewApplicationLifetime' "$root/src/Tapal.UI/App.axaml.cs" ||
  fail "shared mobile lifetime is missing"
grep -q 'UIDeviceFamily' "$root/src/Tapal.Platform.iOS/Info.plist" ||
  fail "iPhone/iPad device family declaration is missing"
grep -q '"schemaVersion": 1' "$provider_matrix" ||
  fail "provider matrix schema is missing"
grep -q 'scripts/check-theme-contract.sh' "$theme_report" ||
  fail "theme contract report is missing"

if grep -R -n '/Users/' "$public_summary" "$repository_structure" >/dev/null; then
  fail "public status documentation contains a machine-specific user path"
fi

echo "Canonical public product status check passed."
