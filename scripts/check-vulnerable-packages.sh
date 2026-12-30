#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
report="$(mktemp "${TMPDIR:-/tmp}/tapal-vulnerable-packages.XXXXXX.json")"
trap 'rm -f "$report"' EXIT

cd "$root"
# stdoutStep selects the genuine terminal package-list JSON, after shared cleanup.
# The bootstrap preparation receipt goes to stderr; all report checks stay below.
if ! bash scripts/tapal-sdk-phase.sh vulnerabilities > "$report"; then
  cat "$report" >&2
  exit 1
fi

python3 - "$report" <<'PY'
import json
import pathlib
import sys

path = pathlib.Path(sys.argv[1])
with path.open(encoding="utf-8") as handle:
    report = json.load(handle)

projects = report.get("projects")
if not isinstance(projects, list) or not projects:
    raise SystemExit("NuGet vulnerability audit returned no projects.")

findings = []

def inspect(value, context):
    if isinstance(value, dict):
        package_context = value.get("id") or value.get("name") or context
        vulnerabilities = value.get("vulnerabilities")
        if isinstance(vulnerabilities, list) and vulnerabilities:
            findings.append((package_context, value.get("resolvedVersion"), vulnerabilities))
        for key, child in value.items():
            inspect(child, package_context if key != "projects" else context)
    elif isinstance(value, list):
        for child in value:
            inspect(child, context)

inspect(report, "unknown package")
if findings:
    for package, version, vulnerabilities in findings:
        print(f"Vulnerable package: {package} {version or ''}".rstrip(), file=sys.stderr)
        for vulnerability in vulnerabilities:
            print(f"  {vulnerability}", file=sys.stderr)
    raise SystemExit(1)

print(f"NuGet vulnerability audit passed ({len(projects)} projects).")
PY
