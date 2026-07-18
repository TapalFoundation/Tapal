#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

dotnet restore Tapal.Desktop.slnx --disable-parallel
dotnet build Tapal.Desktop.slnx --configuration Release --no-restore -m:1 /nodeReuse:false
dotnet test Tapal.Desktop.slnx --configuration Release --no-build -m:1 /nodeReuse:false
dotnet format Tapal.Desktop.slnx --verify-no-changes --no-restore --verbosity minimal
bash scripts/check-format.sh
bash scripts/check-production-readiness-plan.sh
bash scripts/check-canonical-product-status.sh
bash scripts/check-theme-contract.sh
bash scripts/provider-matrix.sh --validate-only
bash scripts/ui-human-smoke.sh --validate
bash scripts/stress-security-suite.sh --validate
bash scripts/check-sensitive-content.sh

public_export_root="$(mktemp -d "${TMPDIR:-/tmp}/tapal-public-export.XXXXXX")"
trap 'rm -rf "$public_export_root"' EXIT
bash scripts/export-public-tree.sh "$public_export_root/App"

echo "Tapal core, UI, architecture, desktop, and public-source gates passed."
