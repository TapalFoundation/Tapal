#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
matrix="$root/docs/release/provider-action-certification.json"
mode="${1:---validate-only}"

case "$mode" in
  --validate-only|--contract-only|--certified-real-accounts)
    ;;
  *)
    echo "Usage: $0 [--validate-only|--contract-only|--certified-real-accounts]" >&2
    exit 2
    ;;
esac

python3 - "$root" "$matrix" "$mode" <<'PY'
import datetime
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1]).resolve()
matrix_path = pathlib.Path(sys.argv[2])
mode = sys.argv[3]

with matrix_path.open(encoding="utf-8") as handle:
    data = json.load(handle)

errors = []
if data.get("schemaVersion") != 1:
    errors.append("schemaVersion must be 1")
if data.get("authority") != "workspace-private-goal-checklist":
    errors.append("provider certification JSON must not claim a second task authority")
if data.get("projectionRole") != "provider-claim-evidence-metadata-only":
    errors.append("provider certification JSON must identify its dated projection role")
if data.get("sourceOfTruth") != "Requirements/Execution/tapal-ongoing-goal-checklist.md":
    errors.append("provider certification JSON must identify the sole private goal checklist")
if data.get("publicSummary") != "docs/release/public-readiness-status.md":
    errors.append("provider certification JSON must identify the separate public summary")
if data.get("projectionAsOf") != data.get("updated"):
    errors.append("provider certification JSON projection date must match its source inventory date")

allowed = set(data.get("allowedClassifications", []))
required_actions = data.get("requiredActionGroups", [])
strict_core_actions = data.get("strictCoreActionGroups", [])
providers = data.get("providers", [])
required_provider_ids = {
    "gmail-native",
    "microsoft-graph",
    "custom-imap-smtp",
    "icloud",
    "yahoo-aol",
    "fastmail",
    "zoho",
    "godaddy-professional",
    "godaddy-microsoft-365",
    "gmx-com",
    "mailbox-org",
    "pop3-import",
}

if not allowed:
    errors.append("allowedClassifications is empty")
if len(required_actions) < 9 or len(set(required_actions)) != len(required_actions):
    errors.append("requiredActionGroups must contain at least nine unique groups")
if len(strict_core_actions) < 7 or not set(strict_core_actions).issubset(set(required_actions)):
    errors.append("strictCoreActionGroups must contain at least seven required action groups")
if len(providers) < 10:
    errors.append("at least ten provider families are required")

provider_ids = [provider.get("id") for provider in providers]
if len(provider_ids) != len(set(provider_ids)):
    errors.append("provider ids must be unique")
missing_provider_ids = sorted(required_provider_ids - set(provider_ids))
if missing_provider_ids:
    errors.append(f"missing provider families: {', '.join(missing_provider_ids)}")

strict_failures = []
for provider in providers:
    provider_id = provider.get("id", "(missing-id)")
    if not isinstance(provider.get("releaseAdvertised"), bool):
        errors.append(f"{provider_id}: releaseAdvertised must be an explicit boolean")
    actions = provider.get("actions", {})
    missing_actions = [action for action in required_actions if action not in actions]
    if missing_actions:
        errors.append(f"{provider_id} missing action groups: {', '.join(missing_actions)}")
    for action, classification in actions.items():
        if action not in required_actions:
            errors.append(f"{provider_id} has unknown action group {action}")
        if classification not in allowed:
            errors.append(f"{provider_id}/{action} has invalid classification {classification!r}")

    evidence_paths = provider.get("contractEvidence", [])
    if not evidence_paths:
        errors.append(f"{provider_id} has no contract evidence")
    for relative in evidence_paths:
        candidate = (root / relative).resolve()
        try:
            candidate.relative_to(root)
        except ValueError:
            errors.append(f"{provider_id} contract evidence escapes repository: {relative}")
            continue
        if not candidate.is_file():
            errors.append(f"{provider_id} contract evidence is missing: {relative}")

    limitation = provider.get("limitation")
    if not isinstance(limitation, str) or not limitation.strip():
        errors.append(f"{provider_id} must state its current limitation")

    if mode == "--certified-real-accounts" and provider.get("releaseAdvertised") is True:
        certification = provider.get("liveCertification", {})
        live_paths = certification.get("evidence", [])
        if certification.get("status") != "passed" or not live_paths:
            strict_failures.append(f"{provider_id}: approved live certification is missing")
        for relative in live_paths:
            candidate = (root / relative).resolve()
            try:
                candidate.relative_to(root)
            except ValueError:
                strict_failures.append(f"{provider_id}: live evidence escapes repository: {relative}")
                continue
            if not candidate.is_file():
                strict_failures.append(f"{provider_id}: live evidence is missing: {relative}")
        for action in strict_core_actions:
            if actions.get(action) in {"Unsupported", "Imported or Read-Only"}:
                strict_failures.append(
                    f"{provider_id}/{action}: release-advertised required action is {actions.get(action)}"
                )


# Keep the legacy nine-group schema for existing consumers. The exact ledger is
# an additional, fail-closed review inventory; null surface slots mean unknown.
ledger = data.get("exactReviewLedger")
exact_actions = []
surfaces = []
rows = []
if not isinstance(ledger, dict) or ledger.get("schemaVersion") != 1:
    errors.append("exactReviewLedger schemaVersion must be 1")
else:
    if ledger.get("reviewStatus") not in {"unreviewed", "in-progress", "reviewed"} or ledger.get("notCertification") is not True:
        errors.append("exactReviewLedger needs an explicit review state and must not itself claim certification")
    if ledger.get("canonicalSection") != "§8.2":
        errors.append("exactReviewLedger must identify canonical section §8.2")
    exact_actions = ledger.get("actions", [])
    expected_action_ids = [f"action-{number:02d}" for number in range(1, 27)]
    if not isinstance(exact_actions, list) or len(exact_actions) != 26 or any(not isinstance(action, dict) for action in exact_actions) or [action.get("id") for action in exact_actions] != expected_action_ids:
        errors.append("exactReviewLedger must contain canonical action-01 through action-26 exactly once")
        exact_actions = []
    elif any(not isinstance(action.get("canonicalContract"), str) or not action["canonicalContract"].strip() or not isinstance(action.get("canonicalLineAtCapture"), int) for action in exact_actions):
        errors.append("exactReviewLedger actions need contract text and dated source line")
    surfaces = ledger.get("requiredClaimSurfaces", [])
    expected_surfaces = {"setup", "settings", "disabled-action-tooltip", "cleaning-assistant", "composer", "reader", "readme", "release-notes", "support-export", "marketing"}
    if not isinstance(surfaces, list) or len(surfaces) != 10 or set(surfaces) != expected_surfaces:
        errors.append("exactReviewLedger must contain the ten canonical claim surfaces exactly once")
        surfaces = []
    template = ledger.get("missingSurfaceReviewTemplate")
    if template != {"present": None, "claimText": None, "reviewer": None, "verifiedAt": None, "evidence": [], "expiresAt": None, "limitation": None}:
        errors.append("missingSurfaceReviewTemplate must state every missing field explicitly")
    rows = ledger.get("rows", [])
    if not isinstance(rows, list):
        errors.append("exactReviewLedger rows must be an array")
        rows = []
    expected_pairs = {(provider_id, action["id"]) for provider_id in provider_ids for action in exact_actions}
    expected_ordered_pairs = [(provider_id, action["id"]) for provider_id in provider_ids for action in exact_actions]
    actual_pairs = [(row.get("providerId"), row.get("actionId")) for row in rows if isinstance(row, dict)]
    if any(not isinstance(provider_id, str) or not isinstance(action_id, str) for provider_id, action_id in actual_pairs):
        errors.append("exactReviewLedger row ids must be strings")
    elif len(actual_pairs) != len(rows) or len(actual_pairs) != len(expected_pairs) or set(actual_pairs) != expected_pairs:
        errors.append("exactReviewLedger rows must cover each listed provider and each canonical action exactly once")
    elif actual_pairs != expected_ordered_pairs:
        errors.append("exactReviewLedger rows must follow provider and canonical action order")
    if all(isinstance(provider_id, str) and isinstance(action_id, str) for provider_id, action_id in actual_pairs) and len(set(actual_pairs)) != len(actual_pairs):
        errors.append("exactReviewLedger has duplicate provider/action rows")
    for row in rows:
        if not isinstance(row, dict):
            continue
        pair = f'{row.get("providerId")}/{row.get("actionId")}'
        if row.get("reviewState") not in {"unreviewed", "reviewed"}:
            errors.append(f"{pair}: invalid exact review state")
        if row.get("classification") is not None and row.get("classification") not in allowed:
            errors.append(f"{pair}: invalid exact classification")
        if row.get("reviewState") == "unreviewed" and (row.get("classification") is not None or row.get("liveCertification") != {"status": "missing", "reviewer": None, "verifiedAt": None, "expiresAt": None, "evidence": []} or row.get("reviewer") is not None or row.get("verifiedAt") is not None or row.get("expiresAt") is not None or row.get("sourceEvidence") != []):
            errors.append(f"{pair}: unreviewed row cannot imply exact classification, review, or live certification")
        if not isinstance(row.get("sourceEvidence"), list) or not isinstance(row.get("liveCertification"), dict) or not isinstance(row["liveCertification"].get("evidence"), list):
            errors.append(f"{pair}: exact source/live evidence must be arrays")
        surface_reviews = row.get("claimSurfaceReviews")
        if not isinstance(surface_reviews, dict) or set(surface_reviews) != set(surfaces):
            errors.append(f"{pair}: claim-surface review map must contain exactly ten canonical slots")
        elif any(review is not None and not isinstance(review, dict) for review in surface_reviews.values()):
            errors.append(f"{pair}: claim-surface review must be null or an explicit object")


def valid_current_review(record, evidence_key):
    if not isinstance(record, dict) or not isinstance(record.get("reviewer"), str) or not record["reviewer"].strip():
        return False
    try:
        verified = datetime.date.fromisoformat(record["verifiedAt"])
        expires = datetime.date.fromisoformat(record["expiresAt"])
    except (KeyError, TypeError, ValueError):
        return False
    if verified > datetime.date.today() or expires < datetime.date.today() or expires < verified:
        return False
    evidence = record.get(evidence_key)
    if not isinstance(evidence, list) or not evidence:
        return False
    for relative in evidence:
        if not isinstance(relative, str) or not relative:
            return False
        candidate = (root / relative).resolve()
        try:
            candidate.relative_to(root)
        except ValueError:
            return False
        if not candidate.is_file():
            return False
    return True


if mode == "--certified-real-accounts" and isinstance(ledger, dict):
    if ledger.get("reviewStatus") != "reviewed":
        strict_failures.append("exact review ledger has not been marked reviewed")
    advertised = {provider["id"] for provider in providers if provider.get("releaseAdvertised") is True}
    for provider_id in sorted(advertised):
        provider_rows = [row for row in rows if isinstance(row, dict) and row.get("providerId") == provider_id]
        missing_rows = 0
        missing_surfaces = 0
        for row in provider_rows:
            if row.get("reviewState") != "reviewed" or row.get("classification") not in allowed or not valid_current_review(row, "sourceEvidence") or not isinstance(row.get("accountScope"), str) or not row["accountScope"].strip() or not isinstance(row.get("limitation"), str) or not row["limitation"].strip():
                missing_rows += 1
            live = row.get("liveCertification", {})
            if not isinstance(live, dict) or live.get("status") not in {"passed", "not-applicable"} or not valid_current_review(live, "evidence"):
                missing_rows += 1
            elif live["status"] == "not-applicable" and row.get("classification") != "Unsupported":
                missing_rows += 1
            reviews = row.get("claimSurfaceReviews", {})
            for surface in surfaces:
                review = reviews.get(surface) if isinstance(reviews, dict) else None
                if not isinstance(review, dict) or not isinstance(review.get("present"), bool) or not valid_current_review(review, "evidence"):
                    missing_surfaces += 1
                elif review["present"] and (not isinstance(review.get("claimText"), str) or not review["claimText"].strip() or not isinstance(review.get("limitation"), str) or not review["limitation"].strip()):
                    missing_surfaces += 1
                elif not review["present"] and review.get("claimText") is not None:
                    missing_surfaces += 1
        if missing_rows or missing_surfaces:
            strict_failures.append(f"{provider_id}: {missing_rows} exact action review/live fields and {missing_surfaces} claim-surface slots remain missing, stale, or invalid")

if errors:
    for error in errors:
        print(f"Provider matrix error: {error}", file=sys.stderr)
    raise SystemExit(1)

print(f"Provider matrix schema passed ({len(providers)} providers, {len(required_actions)} broad groups, {len(exact_actions)} exact actions, {len(rows)} exact rows, {len(surfaces)} claim surfaces).")
if mode == "--certified-real-accounts" and strict_failures:
    print("Real-provider certification gate is not satisfied:", file=sys.stderr)
    for failure in strict_failures:
        print(f"  - {failure}", file=sys.stderr)
    raise SystemExit(1)
PY

if [[ "$mode" == "--contract-only" ]]; then
  cd "$root"
  # Keep the exact two project/filter surfaces, each with its own matching
  # restore/build/test phase. This is still contract evidence, not live approval.
  bash scripts/tapal-sdk-phase.sh provider-integration
  bash scripts/tapal-sdk-phase.sh provider-ui
fi

echo "Tapal provider matrix gate passed in $mode mode."
