#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal contributors.
set -euo pipefail

if [[ "$#" -eq 0 ]]; then
  echo "Usage: bash scripts/bootstrap-owned-sdk.sh [--host-cache-root <absolute-existing-root>] <restore|build|test|pack|publish|msbuild> [arguments...] | phase <absolute-consumer-plan.json> [-p:Name=value...] | phase-output <shared-reader-operands>" >&2
  exit 2
fi
host_cache_arguments=()
if [[ "$1" == --host-cache-root ]]; then
  if [[ "$#" -lt 3 ]]; then
    echo "--host-cache-root requires a location and an SDK command or phase." >&2
    exit 2
  fi
  host_cache_arguments=(--host-cache-root "$2")
  shift 2
  if [[ "$1" == phase-output ]]; then
    echo "phase-output reads existing metadata and does not select an SDK host cache." >&2
    exit 2
  fi
fi
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
cd "$root"
python="${TAPAL_PYTHON:-python3}"
included_framework="$root/../Dependencies/InnvtFramework"
fallback_framework="$root/../../../Framework"
selector_locations=("$included_framework" "$fallback_framework")
selector_arguments=(
  --included-root "$included_framework"
  --fallback-root "$fallback_framework"
  --required-marker scripts/bootstrap-owned-sdk.py
  --required-marker scripts/run-dotnet.py
)
if [[ "$1" == phase-output ]]; then
  selector_arguments+=(--required-marker scripts/sdk-build-output.py)
fi
if [[ "${INNVT_FRAMEWORK_ROOT+x}" == x ]]; then
  selector_locations=("$INNVT_FRAMEWORK_ROOT" "${selector_locations[@]}")
  selector_arguments+=(--explicit-root "$INNVT_FRAMEWORK_ROOT")
fi
# Locate trusted common tooling only; its location does not select the root.
# The common CLI owns selection, including empty or broken explicit inputs.
selector=""
for location in "${selector_locations[@]}"; do
  if [[ -n "$location" && -f "$location/scripts/framework_root.py" && ! -L "$location/scripts/framework_root.py" ]]; then
    selector="$location/scripts/framework_root.py"
    break
  fi
done
if [[ -z "$selector" ]]; then
  echo "A trusted Innvt Framework checkout containing scripts/framework_root.py is required." >&2
  exit 2
fi
framework="$("$python" "$selector" "${selector_arguments[@]}")"
if [[ "$1" == phase-output ]]; then
  shift
  # Metadata reading follows the same canonical checkout selection and does not
  # find an SDK, append MSBuild operands or execute another preparation.
  exec "$python" "$framework/scripts/sdk-build-output.py" \
    --consumer-root "$root" --consumer-name Tapal "$@"
fi
dotnet="${TAPAL_DOTNET:-$(command -v dotnet)}"
for argument in "$@"; do
  if [[ "$argument" == *[Ii][Nn][Nn][Vv][Tt][Ff][Rr][Aa][Mm][Ee][Ww][Oo][Rr][Kk][Rr][Oo][Oo][Tt]* ]]; then
    echo "This wrapper owns InnvtFrameworkRoot; select its checkout with INNVT_FRAMEWORK_ROOT." >&2
    exit 2
  fi
  if [[ "$argument" == *[Ii][Nn][Nn][Vv][Tt][Bb][Uu][Ii][Ll][Dd][Aa][Rr][Tt][Ii][Ff][Aa][Cc][Tt][Ss][Bb][Aa][Ss][Ee]* ]]; then
    echo "This wrapper owns the Tapal artifact base; omit a conflicting output-root override." >&2
    exit 2
  fi
done
# The shared producer owns source capture, package/feed/cache, process custody
# and command validation. This adapter supplies only the genuine Tapal inputs.
exec "$python" "$framework/scripts/bootstrap-owned-sdk.py" \
  --consumer-root "$root" --consumer-name Tapal --dotnet "$dotnet" \
  --host-config "$root/NuGet.Config" --owned-source-key innvt-owned-sdk \
  ${host_cache_arguments[@]+"${host_cache_arguments[@]}"} -- \
  "$@" "-p:InnvtFrameworkRoot=$framework" "-p:InnvtBuildArtifactsBase=$root/.artifacts/"
