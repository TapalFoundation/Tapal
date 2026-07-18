#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
plan="$root/docs/tapal-production-execution-plan.md"
status="$root/docs/production-readiness-status.json"

fail() {
  echo "Production readiness plan check failed: $*" >&2
  exit 1
}

[[ -f "$plan" ]] || fail "missing $plan"
[[ -f "$status" ]] || fail "missing $status"

python3 - "$root" "$status" <<'PY' || fail "status JSON release-train metadata is incomplete"
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1]).resolve()
status_path = pathlib.Path(sys.argv[2])
with status_path.open(encoding="utf-8") as handle:
    data = json.load(handle)

errors = []
if data.get("schemaVersion") != 3:
    errors.append("schemaVersion must be 3")
if data.get("plan") != "docs/tapal-production-execution-plan.md":
    errors.append("status must point to the canonical execution plan")
if data.get("status") != "in-progress":
    errors.append("overall status must remain in-progress until final production evidence exists")

trains = data.get("trains", [])
expected_ids = set(range(12))
actual_ids = {train.get("id") for train in trains}
if actual_ids != expected_ids:
    errors.append(f"release train ids {sorted(actual_ids)} do not match 0-11")

allowed_statuses = {"not-started", "in-progress", "complete", "blocked"}
required_fields = ("name", "owner", "verificationCommand", "releaseGate")
for train in trains:
    train_id = train.get("id", "?")
    if train.get("status") not in allowed_statuses:
        errors.append(f"Train {train_id} has invalid status {train.get('status')!r}")
    for field in required_fields:
        value = train.get(field)
        if not isinstance(value, str) or not value.strip():
            errors.append(f"Train {train_id} missing {field}")

if any(train.get("id") != 0 and train.get("status") == "complete" for train in trains):
    errors.append("only the evidenced reconciliation baseline may currently be complete")
if next((train for train in trains if train.get("id") == 3), {}).get("status") != "blocked":
    errors.append("provider train must remain blocked until interactive OAuth and approved live evidence exist")
if next((train for train in trains if train.get("id") == 11), {}).get("status") != "blocked":
    errors.append("distribution train must remain blocked until trusted signing/notarization authority exists")

for train in trains:
    command = train["verificationCommand"].split()[0]
    if command.startswith("scripts/") and not (root / command).is_file():
        errors.append(f"Train {train['id']} verification script is missing: {command}")

if errors:
    for error in errors:
        print(error, file=sys.stderr)
    raise SystemExit(1)
PY

grep -q '# Tapal Production-Ready Revamp' "$plan" || fail "canonical plan title is missing"
grep -q '### Train 0 — Reconciliation and Baseline' "$plan" || fail "Train 0 is missing"
grep -q '### Train 11 — Distribution and Release Candidate' "$plan" || fail "Train 11 is missing"
grep -q '## 22. Production Definition of Done' "$plan" || fail "production definition of done is missing"

grep -q '"productionTarget": "desktop-v1"' "$status" || fail "desktop target drifted"
grep -q '"aiPosture": "local-only"' "$status" || fail "local-only AI posture drifted"
grep -q '"providerStrategy": "certified-core-plus-generic-imap-smtp"' "$status" || fail "provider strategy drifted"
grep -q 'provider-matrix.sh --certified-real-accounts' "$status" || fail "strict provider gate is missing"
grep -q 'ui-human-smoke.sh --certified' "$status" || fail "strict human UI gate is missing"
grep -q 'stress-security-suite.sh --release' "$status" || fail "strict stress/security gate is missing"

echo "Production readiness plan check passed (12 canonical release trains)."
