#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
report="$(mktemp "${TMPDIR:-/tmp}/tapal-vulnerable-packages.XXXXXX.json")"
audit_dir=""
cleanup() {
  rm -f "$report"
  if [ -n "$audit_dir" ] && [ -d "$audit_dir" ]; then
    rm -rf "$audit_dir"
  fi
}
trap cleanup EXIT

cd "$root"
framework_mode="${InnvtFrameworkMode:-}"
if [ -z "$framework_mode" ] && { [ "${GITHUB_ACTIONS:-}" = "true" ] || [ "${CI:-}" = "true" ]; }; then
  framework_mode="OpenSource"
fi

if [ "$framework_mode" = "OpenSource" ] && [ -z "${TAPAL_DESKTOP_NATIVE_ROOT:-}" ]; then
  dotnet_exe="${TAPAL_DOTNET:-$(command -v dotnet)}"
  audit_dir="$(mktemp -d "${TMPDIR:-/tmp}/tapal-oss-vuln-audit.XXXXXX")"
  python3 - "$root/Directory.Packages.props" "$audit_dir" <<'PY'
import pathlib
import sys
import xml.etree.ElementTree as ET

props_path = pathlib.Path(sys.argv[1])
out_dir = pathlib.Path(sys.argv[2])

excluded_prefixes = ("Innvt.Framework.", "Xamarin.AndroidX.")
excluded_exact = {
    "SQLitePCLRaw.core",
    "Avalonia.Android",
    "Avalonia.iOS",
    "SkiaSharp.NativeAssets.Android",
    "SkiaSharp.NativeAssets.iOS",
    "SkiaSharp.NativeAssets.WebAssembly",
    "HarfBuzzSharp.NativeAssets.Android",
    "HarfBuzzSharp.NativeAssets.iOS",
    "HarfBuzzSharp.NativeAssets.WebAssembly",
}

root_el = ET.parse(props_path).getroot()
refs = []
seen = set()
for el in root_el.iter("PackageVersion"):
    pkg = el.attrib.get("Include", "").strip()
    ver = el.attrib.get("Version", "").strip()
    if not pkg or not ver or "$" in ver:
        continue
    if pkg in excluded_exact or any(pkg.startswith(p) for p in excluded_prefixes):
        continue
    if pkg in seen:
        continue
    seen.add(pkg)
    refs.append((pkg, ver))

if not refs:
    raise SystemExit("No public NuGet packages extracted from Directory.Packages.props.")

(out_dir / "NuGet.Config").write_text(
    '<?xml version="1.0" encoding="utf-8"?>\n'
    '<configuration>\n'
    '  <packageSources>\n'
    '    <clear />\n'
    '    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />\n'
    '  </packageSources>\n'
    '</configuration>\n',
    encoding="utf-8",
)

pkg_lines = "\n".join(
    f'    <PackageReference Include="{pkg}" Version="{ver}" />'
    for pkg, ver in refs
)
(out_dir / "TapalPublicNuGetAudit.csproj").write_text(
    '<Project Sdk="Microsoft.NET.Sdk">\n'
    '  <PropertyGroup>\n'
    '    <TargetFramework>net10.0</TargetFramework>\n'
    '    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n'
    '    <NuGetAudit>true</NuGetAudit>\n'
    '  </PropertyGroup>\n'
    '  <ItemGroup>\n'
    f'{pkg_lines}\n'
    '  </ItemGroup>\n'
    '</Project>\n',
    encoding="utf-8",
)
PY
  "$dotnet_exe" restore "$audit_dir/TapalPublicNuGetAudit.csproj" \
    --configfile "$audit_dir/NuGet.Config" -m:1 -nr:false --disable-build-servers >/dev/null
  "$dotnet_exe" list "$audit_dir/TapalPublicNuGetAudit.csproj" \
    package --vulnerable --include-transitive --format json > "$report"
else
  # stdoutStep selects the genuine terminal package-list JSON, after shared cleanup.
  # The bootstrap preparation receipt goes to stderr; all report checks stay below.
  if ! bash scripts/tapal-sdk-phase.sh vulnerabilities > "$report"; then
    cat "$report" >&2
    exit 1
  fi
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
