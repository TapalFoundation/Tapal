#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

cd "$root"

dotnet restore Tapal.slnx --disable-parallel
dotnet build Tapal.slnx --configuration Release --no-restore -m:1
dotnet test Tapal.slnx --configuration Release --no-build -m:1
bash "$root/scripts/check-format.sh"
bash "$root/scripts/check-production-readiness-plan.sh"
bash "$root/scripts/check-canonical-product-status.sh"
bash "$root/scripts/check-theme-contract.sh"
bash "$root/scripts/provider-matrix.sh" --validate-only
bash "$root/scripts/ui-human-smoke.sh" --validate
bash "$root/scripts/stress-security-suite.sh" --validate
bash -n "$root/scripts/check-public-tree.sh"
bash -n "$root/scripts/check-sensitive-content.sh"
bash -n "$root/scripts/export-public-tree.sh"
bash -n "$root/scripts/package-tapal.sh"
bash -n "$root/scripts/run-production-scale-tests.sh"
bash -n "$root/scripts/check-production-readiness-plan.sh"
bash -n "$root/scripts/check-canonical-product-status.sh"
bash -n "$root/scripts/check-theme-contract.sh"
bash -n "$root/scripts/provider-matrix.sh"
bash -n "$root/scripts/ui-human-smoke.sh"
bash -n "$root/scripts/stress-security-suite.sh"
bash -n "$root/scripts/verify-macos-dmg.sh"
bash -n "$root/scripts/smoke-macos-packaged-ui.sh"
bash -n "$root/scripts/smoke-macos-packaged-visual.sh"
bash -n "$root/scripts/smoke-macos-packaged-state-visual.sh"

echo "Tapal automated baseline readiness checks passed. Strict live-provider, human-UI, stress/soak, signing, and notarization gates remain separate."
