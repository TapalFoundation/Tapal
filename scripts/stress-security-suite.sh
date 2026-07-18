#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
mode="${1:---validate}"
evidence_path="${TAPAL_STRESS_SECURITY_EVIDENCE:-$root/docs/release/evidence/stress-security-certification.template.json}"

case "$mode" in
  --validate|--quick|--release)
    ;;
  *)
    echo "Usage: $0 [--validate|--quick|--release]" >&2
    exit 2
    ;;
esac

validate_evidence() {
  local strict="$1"
  python3 - "$evidence_path" "$strict" <<'PY'
import json
import pathlib
import sys

path = pathlib.Path(sys.argv[1])
strict = sys.argv[2] == "1"
if not path.is_file():
    raise SystemExit(f"Stress/security evidence file is missing: {path}")
with path.open(encoding="utf-8") as handle:
    data = json.load(handle)

required = {
    "production-scale",
    "eight-hour-soak",
    "sleep-wake",
    "network-interruption",
    "disk-full",
    "corrupt-database-or-wal",
    "secure-store-fail-closed",
    "diagnostic-redaction",
    "hostile-html-and-attachment",
}
errors = []
if data.get("schemaVersion") != 1:
    errors.append("schemaVersion must be 1")
scenarios = data.get("scenarios", {})
missing = sorted(required - set(scenarios))
if missing:
    errors.append(f"missing scenarios: {', '.join(missing)}")
if strict:
    if data.get("kind") != "evidence" or data.get("result") != "pass":
        errors.append("strict release evidence requires kind=evidence and result=pass")
    if not data.get("reviewedAt") or not data.get("packageSha256"):
        errors.append("strict release evidence requires reviewedAt and packageSha256")
    if any(scenarios.get(item) != "pass" for item in required):
        errors.append("every required stress/security scenario must pass")
    findings = data.get("findings", {})
    if findings.get("p0") != 0 or findings.get("p1") != 0:
        errors.append("strict release evidence requires zero P0 and P1 findings")
    measurements = data.get("measurements", {})
    if any(measurements.get(name) is None for name in ("idleCpuPercent", "rssMiB", "physicalFootprintMiB", "peakPhysicalFootprintMiB")):
        errors.append("strict release evidence requires CPU, RSS, and footprint measurements")

if errors:
    for error in errors:
        print(f"Stress/security evidence error: {error}", file=sys.stderr)
    raise SystemExit(1)
print("Stress/security evidence schema passed." if not strict else "Stress/security release evidence passed.")
PY
}

validate_evidence 0
if [[ "$mode" == "--validate" ]]; then
  exit 0
fi

cd "$root"
bash scripts/check-sensitive-content.sh
dotnet test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj \
  --configuration Release \
  --no-build \
  --no-restore \
  -m:1 \
  --filter "FullyQualifiedName~HighProfileSecurityTests|FullyQualifiedName~ReleaseHardeningTests" \
  --nologo
bash scripts/run-production-scale-tests.sh

if [[ "$mode" == "--release" ]]; then
  validate_evidence 1
fi

echo "Tapal stress/security gate passed in $mode mode."
