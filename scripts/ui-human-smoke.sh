#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
mode="${1:---validate}"
app_path="${TAPAL_UI_HUMAN_APP:-$root/artifacts/alpha/osx-arm64/Tapal.app}"
evidence_path="${TAPAL_UI_HUMAN_EVIDENCE:-$root/docs/release/evidence/ui-human-certification.template.json}"
output_dir="${TAPAL_UI_HUMAN_OUTPUT_DIR:-$root/artifacts/ui-human-smoke}"

case "$mode" in
  --validate|--capture|--desktop-sizes|--certified)
    ;;
  *)
    echo "Usage: $0 [--validate|--capture|--desktop-sizes|--certified]" >&2
    exit 2
    ;;
esac

validate_evidence() {
  local strict="$1"
  python3 - "$root" "$evidence_path" "$strict" <<'PY'
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1]).resolve()
path = pathlib.Path(sys.argv[2])
strict = sys.argv[3] == "1"

if not path.is_file():
    raise SystemExit(f"UI human evidence file is missing: {path}")
with path.open(encoding="utf-8") as handle:
    data = json.load(handle)

required_tasks = {
    "explain-tapal-and-choose-first-action",
    "start-account-setup-without-technical-knowledge",
    "identify-what-needs-attention",
    "read-and-safely-act-on-message",
    "compose-with-correct-identity-and-attachment",
    "recover-draft-or-send-failure",
    "find-old-message-or-attachment",
    "stop-future-clutter-without-deleting-current-mail",
    "complete-safe-cleanup-decision",
    "handle-offline-reconnect-provider-limit",
    "change-and-reset-preference",
    "explain-what-leaves-the-mac",
    "complete-core-path-without-pointer",
}
errors = []
if data.get("schemaVersion") != 1:
    errors.append("schemaVersion must be 1")
tasks = data.get("humanTasks", {})
missing = sorted(required_tasks - set(tasks))
if missing:
    errors.append(f"missing human tasks: {', '.join(missing)}")

if strict:
    if data.get("kind") != "evidence":
        errors.append("strict certification requires kind=evidence, not a template")
    if data.get("result") != "pass":
        errors.append("strict certification requires result=pass")
    if not data.get("reviewedAt") or not data.get("reviewer") or not data.get("packageSha256"):
        errors.append("strict certification requires reviewer, reviewedAt, and packageSha256")
    if any(tasks.get(task) != "pass" for task in required_tasks):
        errors.append("every required human task must pass")
    findings = data.get("findings", {})
    if findings.get("p0") != 0 or findings.get("p1") != 0:
        errors.append("strict certification requires zero P0 and P1 findings")
    profiles = data.get("profiles", [])
    required_profiles = {"light", "dark", "high-contrast", "reduced-motion", "compact", "comfortable", "dense", "minimum", "laptop", "desktop", "ultrawide"}
    if not required_profiles.issubset(set(profiles)):
        errors.append("strict certification is missing required theme, density, motion, or size profiles")
    screenshots = data.get("screenshots", [])
    if not screenshots:
        errors.append("strict certification requires screenshot evidence")
    for relative in screenshots:
        candidate = (root / relative).resolve()
        try:
            candidate.relative_to(root)
        except ValueError:
            errors.append(f"screenshot escapes repository: {relative}")
            continue
        if not candidate.is_file():
            errors.append(f"screenshot is missing: {relative}")

if errors:
    for error in errors:
        print(f"UI human evidence error: {error}", file=sys.stderr)
    raise SystemExit(1)
print("UI human evidence schema passed." if not strict else "UI human certification passed.")
PY
}

if [[ "$mode" == "--validate" ]]; then
  validate_evidence 0
  exit 0
fi

if [[ "$mode" == "--certified" ]]; then
  validate_evidence 1
  exit 0
fi

mkdir -p "$output_dir/fresh" "$output_dir/seeded" "$output_dir/states"
TAPAL_SMOKE_SEED_MAILBOX=0 \
TAPAL_VISUAL_SMOKE_OUTPUT_DIR="$output_dir/fresh" \
  bash "$root/scripts/smoke-macos-packaged-visual.sh" "$app_path"
TAPAL_SMOKE_SEED_MAILBOX=1 \
TAPAL_VISUAL_SMOKE_OUTPUT_DIR="$output_dir/seeded" \
  bash "$root/scripts/smoke-macos-packaged-visual.sh" "$app_path"
TAPAL_STATE_VISUAL_SMOKE_OUTPUT_DIR="$output_dir/states" \
  bash "$root/scripts/smoke-macos-packaged-state-visual.sh" "$app_path"

echo "Automated UI capture completed at $output_dir. Human/keyboard/VoiceOver review is still required; certify it with --certified and a non-template evidence file."
