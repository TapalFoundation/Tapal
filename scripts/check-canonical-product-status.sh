#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
status="$root/docs/release/canonical-product-status.md"
snapshot="$root/docs/release/evidence/source-snapshot.md"
risk_register="$root/docs/release/risk-register.md"
canonical_plan="$root/docs/tapal-production-execution-plan.md"
neutral_dark_evidence="$root/docs/release/evidence/2026-07-11-neutral-dark-and-read-state-slice.md"
control_plane_evidence="$root/docs/release/evidence/2026-07-11-production-control-plane-gates.md"
provider_matrix="$root/docs/release/provider-action-certification.json"
theme_evidence="$root/docs/release/evidence/2026-07-11-theme-token-contract-slice.md"
theme_report="$root/docs/release/theme-token-contrast-report.md"

fail() {
  echo "Canonical product status check failed: $*" >&2
  exit 1
}

for file in "$status" "$snapshot" "$risk_register" "$canonical_plan" "$neutral_dark_evidence" "$control_plane_evidence" "$provider_matrix" "$theme_evidence" "$theme_report"; do
  [[ -f "$file" ]] || fail "missing $file"
done

grep -q 'Authority: `docs/tapal-production-execution-plan.md`' "$status" ||
  fail "canonical authority is missing"
grep -q '| ID | User outcome | Owning modules/files | Source state | UI state |' "$status" ||
  fail "capability matrix schema is missing"
grep -q '| CP-001 |' "$status" || fail "first-run capability is missing"
grep -q '| CP-013 |' "$status" || fail "Cleaning Assistant capability is missing"
grep -q '| CP-022 |' "$status" || fail "theme/accessibility capability is missing"
grep -q '| CP-025 |' "$status" || fail "distribution capability is missing"
grep -q 'No capability in this matrix is currently allowed' "$status" ||
  fail "production-claim guard is missing"

if grep -E '\| (Complete|Done|In progress|Not complete) \|' "$status" >/dev/null; then
  fail "non-canonical release state found"
fi

capability_count="$(grep -c '^| CP-[0-9][0-9][0-9] |' "$status")"
[[ "$capability_count" -ge 26 ]] ||
  fail "expected at least 26 release capabilities, found $capability_count"

grep -q 'The solution root and its parent are not Git repositories' "$snapshot" ||
  fail "source-boundary evidence is missing"
grep -q '| R-001 | P0 |' "$risk_register" || fail "P0 risk register is missing"
grep -q '| R-012 | 2026-07-11 |' "$risk_register" ||
  fail "resolved neutral-dark risk evidence is missing"
grep -q '| R-004 | 2026-07-11 |' "$risk_register" ||
  fail "resolved missing-gate risk evidence is missing"
grep -q 'd1151195a8cb8f167ba871c10a282f3f9e92bcce306c0ccbf49a17e61da86023' "$neutral_dark_evidence" ||
  fail "current neutral-dark package identity is missing"
grep -q '177/177' "$neutral_dark_evidence" ||
  fail "current neutral-dark full UI evidence is missing"
grep -q '12 provider families by 9 action groups' "$control_plane_evidence" ||
  fail "provider/action gate evidence is missing"
grep -q '"schemaVersion": 1' "$provider_matrix" ||
  fail "provider matrix schema is missing"
grep -q '76 brush tokens and 20/20 contrast pairs' "$theme_evidence" ||
  fail "current theme token evidence is missing"
grep -q 'scripts/check-theme-contract.sh' "$theme_report" ||
  fail "theme contract report is missing"

echo "Canonical product status check passed ($capability_count capabilities)."
