#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
status="$root/docs/production-readiness-status.json"
public_summary="$root/docs/release/public-readiness-status.md"

fail() {
  echo "Public readiness status check failed: $*" >&2
  exit 1
}

[[ -f "$status" ]] || fail "missing $status"
[[ -f "$public_summary" ]] || fail "missing $public_summary"

python3 - "$root" "$status" <<'PY' || fail "machine-readable readiness metadata is incomplete"
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1]).resolve()
status_path = pathlib.Path(sys.argv[2])
with status_path.open(encoding="utf-8") as handle:
    data = json.load(handle)

errors = []
if data.get("schemaVersion") != 4:
    errors.append("schemaVersion must be 4")
if data.get("authority") != "workspace-private-goal-checklist":
    errors.append("private workspace authority is missing")
if data.get("projectionRole") != "public-readiness-metadata-only":
    errors.append("public readiness metadata must be a projection, not a task authority")
if data.get("sourceOfTruth") != "Requirements/Execution/tapal-ongoing-goal-checklist.md":
    errors.append("single private goal checklist reference is missing")
if not isinstance(data.get("projectionAsOf"), str) or not data["projectionAsOf"].strip():
    errors.append("public projection date is missing")
if data.get("publicSummary") != "docs/release/public-readiness-status.md":
    errors.append("public summary path is invalid")
if data.get("productionTarget") != "cross-platform-v1":
    errors.append("production target must be cross-platform-v1")
if data.get("status") != "in-progress":
    errors.append("overall status must remain in-progress until final production evidence exists")

platforms = data.get("platforms", [])
expected_current = {"macos", "windows", "android", "ios", "ipados"}
expected_development = {"linux"}
current = {platform.get("id") for platform in platforms if platform.get("releaseScope") == "current"}
development = {platform.get("id") for platform in platforms if platform.get("releaseScope") == "development"}
if current != expected_current:
    errors.append(f"current release platform ids {sorted(current)} do not match {sorted(expected_current)}")
if development != expected_development:
    errors.append(f"development platform ids {sorted(development)} do not match {sorted(expected_development)}")
if len(platforms) != len(expected_current) + len(expected_development):
    errors.append("platform rows must include each current and development platform exactly once")
for platform in platforms:
    if platform.get("releaseScope") not in {"current", "development"}:
        errors.append(f"platform {platform.get('id')} has invalid releaseScope")
    if platform.get("sourceStatus") not in {"not-started", "in-progress", "complete", "blocked"}:
        errors.append(f"platform {platform.get('id')} has invalid sourceStatus")
    if platform.get("certificationStatus") != "blocked":
        errors.append(f"platform {platform.get('id')} must remain blocked until certification evidence exists")
    if not platform.get("host"):
        errors.append(f"platform {platform.get('id')} is missing its host")

trains = data.get("trains", [])
expected_ids = set(range(12))
actual_ids = {train.get("id") for train in trains}
if actual_ids != expected_ids:
    errors.append(f"release train ids {sorted(actual_ids)} do not match 0-11")

allowed_statuses = {"not-started", "in-progress", "complete", "blocked"}
for train in trains:
    train_id = train.get("id", "?")
    if train.get("status") not in allowed_statuses:
        errors.append(f"train {train_id} has invalid status {train.get('status')!r}")
    for field in ("name", "owner", "verificationCommand", "releaseGate"):
        if not isinstance(train.get(field), str) or not train[field].strip():
            errors.append(f"train {train_id} is missing {field}")

    command = train.get("verificationCommand", "").split()
    if command and command[0].startswith("scripts/") and not (root / command[0]).is_file():
        errors.append(f"train {train_id} verification script is missing: {command[0]}")

if next((train for train in trains if train.get("id") == 3), {}).get("status") != "blocked":
    errors.append("provider certification must remain blocked without approved live evidence")
if next((train for train in trains if train.get("id") == 11), {}).get("status") != "blocked":
    errors.append("distribution must remain blocked without trusted platform release evidence")

if errors:
    for error in errors:
        print(error, file=sys.stderr)
    raise SystemExit(1)
PY

grep -q 'not production-ready' "$public_summary" || fail "production-claim guard is missing"
grep -q '| Android |' "$public_summary" || fail "Android status is missing"
grep -q '| iPhone |' "$public_summary" || fail "iPhone status is missing"
grep -q '| iPadOS |' "$public_summary" || fail "iPadOS status is missing"
grep -q 'APK/AAB 16 KB compatibility is CI-enforced' "$public_summary" ||
  fail "Android 16 KB compatibility result is missing"
grep -q 'Keep Android APK/AAB 16 KB package' "$public_summary" ||
  fail "Android 16 KB regression gate is missing"
grep -q 'source-generated iOS trim/AOT contract' "$public_summary" ||
  fail "Apple trim regression gate is missing"
grep -q 'provider-matrix.sh --certified-real-accounts' "$status" || fail "strict provider gate is missing"
grep -q 'ui-human-smoke.sh --certified' "$status" || fail "strict human UI gate is missing"
grep -q 'stress-security-suite.sh --release' "$status" || fail "strict stress/security gate is missing"

echo "Public readiness status check passed (5 current release platforms, 1 development host, 12 release trains)."
