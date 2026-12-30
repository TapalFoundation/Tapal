#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

cd "$root"

# The existing opt-in/category remains exact, with actual restore/build before
# the no-build test inside the same retained preparation and native tuple.
TAPAL_RUN_PRODUCTION_SCALE_TESTS=1 bash scripts/tapal-sdk-phase.sh production-scale
