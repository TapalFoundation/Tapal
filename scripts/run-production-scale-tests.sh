#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

cd "$root"

TAPAL_RUN_PRODUCTION_SCALE_TESTS=1 dotnet test \
  tests/integration/Tapal.IntegrationTests/Tapal.IntegrationTests.csproj \
  --configuration Release \
  --no-build \
  --no-restore \
  -m:1 \
  --filter "Category=ProductionScale" \
  --nologo
