#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -gt 1 ] || { [ "$#" -eq 1 ] && [ "$1" != "--from-public-export" ] && [ "$1" != "--release-baseline" ]; }; then
  echo "Usage: $0 [--from-public-export|--release-baseline]" >&2
  exit 2
fi

from_public_export=false
release_baseline=false
if [ "$#" -eq 1 ]; then
  if [ "$1" = "--from-public-export" ]; then
    from_public_export=true
  else
    release_baseline=true
  fi
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

if [ "$from_public_export" = true ]; then
  if [ -e .git ] || [ -L .git ] || git rev-parse --git-dir >/dev/null 2>&1; then
    echo "Exported-tree mode requires a public source tree without Git metadata." >&2
    exit 2
  fi
  bash scripts/check-public-tree.sh "$root"
  bash scripts/check-sensitive-content.sh "$root"
fi

# Native operand mapping and Configuration validation have one Tapal owner:
# scripts/tapal-sdk-phase.sh, consumed by every named source caller.

# Each fixed preset supplies host data to the one shared prepared phase.

platforms=(desktop-quality)
if [ "$release_baseline" = true ]; then
  platforms+=(android ios)
fi
# Refuse incomplete operand plans before the first SDK/bootstrap invocation.
for platform in "${platforms[@]}"; do bash scripts/tapal-sdk-phase.sh "$platform" --validate-only; done
for platform in "${platforms[@]}"; do bash scripts/tapal-sdk-phase.sh "$platform"; done

# The desktop preset retains .NET formatter verification after its actual matched
# restore/build/test. check-format below is the separate source-file policy.
bash scripts/check-format.sh
bash scripts/check-production-readiness-plan.sh
bash scripts/check-canonical-product-status.sh
bash scripts/check-theme-contract.sh
bash scripts/provider-matrix.sh --validate-only
bash scripts/ui-human-smoke.sh --validate
bash scripts/stress-security-suite.sh --validate
bash scripts/check-sensitive-content.sh

# A public export reserves its fresh parent for read-only interruption review.
# The separate public-export CI job owns that gate; this routine check must not
# create an export and then erase its reservation or possible orphan evidence.
echo "Tapal matched desktop tests and .NET formatting, requested Android/iOS workload/build phases, and existing source checks passed. Live/device/UI, signing, native compatibility, public source/tool distribution and run/tool gates remain separate."
