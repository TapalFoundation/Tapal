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

if errors:
    for error in errors:
        print(f"Provider matrix error: {error}", file=sys.stderr)
    raise SystemExit(1)

print(f"Provider matrix schema passed ({len(providers)} providers, {len(required_actions)} action groups).")
if mode == "--certified-real-accounts" and strict_failures:
    print("Real-provider certification gate is not satisfied:", file=sys.stderr)
    for failure in strict_failures:
        print(f"  - {failure}", file=sys.stderr)
    raise SystemExit(1)
PY

if [[ "$mode" == "--contract-only" ]]; then
  cd "$root"
  dotnet test tests/integration/Tapal.IntegrationTests/Tapal.IntegrationTests.csproj \
    --configuration Release \
    --no-build \
    --no-restore \
    -m:1 \
    --filter "FullyQualifiedName~Provider" \
    --nologo
  dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj \
    --configuration Release \
    --no-build \
    --no-restore \
    -m:1 \
    --filter "FullyQualifiedName~AccountSetupServiceNativeProvisioningTests|FullyQualifiedName~BackgroundSyncCoordinatorTests" \
    --nologo
fi

echo "Tapal provider matrix gate passed in $mode mode."
