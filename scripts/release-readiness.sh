#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

cd "$root"

# One consumer phase owner requires distinct real desktop/Android/iOS inputs,
# matches restore/build/test configuration and RID, and retains the existing
# release source checks. Typed workload/format/package families stay in the
# shared preparation; arbitrary run/tool commands are not forwarded.
bash "$root/scripts/check-core.sh" --release-baseline
bash -n "$root/scripts/check-public-tree.sh"
bash -n "$root/scripts/check-sensitive-content.sh"
bash -n "$root/scripts/export-public-tree.sh"
bash -n "$root/scripts/package-tapal.sh"
bash -n "$root/scripts/bootstrap-owned-sdk.sh"
bash -n "$root/scripts/tapal-sdk-phase.sh"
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
