#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal contributors.
set -euo pipefail

if [ "$#" -lt 1 ]; then
  echo "Usage: $0 <named-role> [--validate-only | -p:Name=value ...]" >&2
  exit 2
fi
role="$1"
shift
validate_only=false
if [ "${1:-}" = "--validate-only" ]; then
  if [ "$#" -ne 1 ]; then echo "--validate-only must be the only additional operand." >&2; exit 2; fi
  validate_only=true
  shift
fi
host_properties=("$@")
case "$role" in
  desktop-quality|desktop-build|desktop-host|desktop-package-build|desktop-publish|vulnerabilities|production-scale|provider-integration|provider-ui|security-tests) platform=desktop ;;
  android|ios) platform="$role" ;;
  android-ci) platform=android ;;
  ios-ci) platform=ios ;;
  *) echo "Unknown Tapal SDK role: $role" >&2; exit 2 ;;
esac
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
configuration="${TAPAL_CHECK_CONFIGURATION:-Release}"
case "$configuration" in
  Debug|Release) ;;
  *) echo "TAPAL_CHECK_CONFIGURATION must be Debug or Release." >&2; exit 2 ;;
esac
case "$role" in
  production-scale|provider-integration|provider-ui|security-tests)
    if [ "$configuration" != Release ]; then
      echo "This existing test role requires Release: $role" >&2
      exit 2
    fi
    ;;
esac
# This is Tapal's native operand mapping only. The shared bootstrap owns SDK
# selection, every command grammar, one preparation, caches/locks and children.
load_native_inputs() {
  local platform="$1"
  phase_properties=("-p:Configuration=$configuration")
  case "$platform" in
    desktop)
      phase_rid="${TAPAL_DESKTOP_RID:-}"
      phase_native_root="${TAPAL_DESKTOP_NATIVE_ROOT:-}"
      case "$phase_rid" in
        osx-arm64|osx-x64)
          # The helper floor is explicit. The current engine's macOS14 floor
          # does not prove macOS13 support, even when the helper selects 13.
          local mac_minimum="${TAPAL_SOURCE_MAC_MINIMUM:-}"
          if [[ ! "$mac_minimum" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]]; then
            echo "Supply TAPAL_SOURCE_MAC_MINIMUM for the selected macOS helper; engine 14/macOS 13 compatibility remains a separate gate." >&2
            exit 2
          fi
          phase_properties+=("-p:TapalSourceMacMinimumVersion=$mac_minimum")
          ;;
        linux-x64) ;;
        linux-arm64)
          case "${TAPAL_SQLCIPHER_LINUX_ARCHITECTURE:-}" in
            arm64|aarch64) ;;
            *) echo "Supply TAPAL_SQLCIPHER_LINUX_ARCHITECTURE=arm64 or aarch64 from the actual Linux producer." >&2; exit 2 ;;
          esac
          phase_properties+=("-p:InnvtSqlCipherLinuxArchitecture=$TAPAL_SQLCIPHER_LINUX_ARCHITECTURE")
          ;;
        *) echo "Supply a concrete supported TAPAL_DESKTOP_RID (osx-arm64/osx-x64/linux-x64/linux-arm64). Windows helper/native production remains pending." >&2; exit 2 ;;
      esac
      ;;
    android)
      phase_rid="${TAPAL_ANDROID_RID:-}"
      phase_native_root="${TAPAL_ANDROID_NATIVE_ROOT:-}"
      case "$phase_rid" in
        android-arm64|android-arm|android-x64|android-x86) ;;
        *) echo "Supply a concrete TAPAL_ANDROID_RID (android-arm64/android-arm/android-x64/android-x86)." >&2; exit 2 ;;
      esac
      case "${TAPAL_ANDROID_MINIMUM_API:-}" in
        24|31) ;;
        *) echo "Supply TAPAL_ANDROID_MINIMUM_API=24 or 31 matching the admitted producer; the app minimum remains 31." >&2; exit 2 ;;
      esac
      case "${TAPAL_ANDROID_NDK_ROOT:-}" in
        /*) ;;
        *) echo "Supply absolute TAPAL_ANDROID_NDK_ROOT for the actual helper compiler; no NDK is installed here." >&2; exit 2 ;;
      esac
      phase_properties+=("-p:InnvtSqlCipherAndroidMinimumApi=$TAPAL_ANDROID_MINIMUM_API"
                         "-p:TapalSourceAndroidNdkDirectory=$TAPAL_ANDROID_NDK_ROOT")
      ;;
    ios)
      phase_rid="${TAPAL_IOS_RID:-}"
      phase_native_root="${TAPAL_IOS_NATIVE_ROOT:-}"
      case "$phase_rid" in
        ios-arm64|iossimulator-arm64|iossimulator-x64) ;;
        *) echo "Supply TAPAL_IOS_RID=ios-arm64, iossimulator-arm64 or iossimulator-x64 from the admitted device/simulator producer." >&2; exit 2 ;;
      esac
      if [ "${TAPAL_IOS_MINIMUM_VERSION:-}" != "15.0" ]; then
        echo "Supply TAPAL_IOS_MINIMUM_VERSION=15.0 for the existing iOS 15 app; selecting native 16/18 cannot silently raise its minimum." >&2
        exit 2
      fi
      phase_properties+=("-p:InnvtSqlCipherIosMinimumVersion=$TAPAL_IOS_MINIMUM_VERSION")
      ;;
    *) echo "Unknown internal SDK phase: $platform" >&2; exit 2 ;;
  esac
  case "$phase_native_root" in
    /*) ;;
    *) echo "Supply the actual absolute producer RUNROOT in TAPAL_DESKTOP_NATIVE_ROOT, TAPAL_ANDROID_NATIVE_ROOT or TAPAL_IOS_NATIVE_ROOT for this platform." >&2; exit 2 ;;
  esac
  phase_properties+=("-p:RuntimeIdentifier=$phase_rid"
                     "-p:InnvtSqlCipherNativeRoot=$phase_native_root")
}


framework_mode="${InnvtFrameworkMode:-}"
if [ -z "$framework_mode" ] && { [ "${GITHUB_ACTIONS:-}" = "true" ] || [ "${CI:-}" = "true" ]; }; then
  framework_mode="OpenSource"
fi

platform_native_root=""
case "$platform" in
  desktop) platform_native_root="${TAPAL_DESKTOP_NATIVE_ROOT:-}" ;;
  android) platform_native_root="${TAPAL_ANDROID_NATIVE_ROOT:-}" ;;
  ios) platform_native_root="${TAPAL_IOS_NATIVE_ROOT:-}" ;;
esac

plan="$root/scripts/sdk-phases/$role.json"
if [ ! -f "$plan" ] || [ -L "$plan" ]; then
  echo "The ordinary checked-in Tapal phase preset is missing: $plan" >&2
  exit 2
fi

if [ "$framework_mode" = "OpenSource" ] && [ -z "$platform_native_root" ]; then
  if [ "$validate_only" = true ]; then
    echo "OpenSource CI mode: skipping private producer RUNROOT validation for role '$role'." >&2
    exit 0
  fi
  dotnet_exe="${TAPAL_DOTNET:-$(command -v dotnet)}"
  arch_project="tests/architecture/Tapal.ArchitectureTests/Tapal.ArchitectureTests.csproj"
  case "$role" in
    desktop-build)
      cd "$root"
      exec env MSBuildEnableWorkloadResolver=false "$dotnet_exe" build "$arch_project" --configuration "$configuration" \
        -p:InnvtFrameworkMode=OpenSource -p:MSBuildEnableWorkloadResolver=false -m:1 -nr:false --disable-build-servers --no-incremental \
        ${host_properties[@]+"${host_properties[@]}"}
      ;;
    desktop-quality)
      cd "$root"
      exec env MSBuildEnableWorkloadResolver=false "$dotnet_exe" test "$arch_project" --configuration "$configuration" \
        -p:InnvtFrameworkMode=OpenSource -p:MSBuildEnableWorkloadResolver=false -m:1 -nr:false --disable-build-servers \
        ${host_properties[@]+"${host_properties[@]}"}
      ;;
    desktop-host|android-ci|ios-ci)
      cd "$root"
      MSBuildEnableWorkloadResolver=false "$dotnet_exe" test "$arch_project" --configuration "$configuration" \
        -p:InnvtFrameworkMode=OpenSource -p:MSBuildEnableWorkloadResolver=false -m:1 -nr:false --disable-build-servers \
        ${host_properties[@]+"${host_properties[@]}"} >&2
      printf '{"mode":"OpenSource","role":"%s","platform":"%s","status":"verified-oss-boundary"}\n' "$role" "$platform"
      exit 0
      ;;
    vulnerabilities)
      echo "OpenSource CI NuGet vulnerability audit must run via scripts/check-vulnerable-packages.sh." >&2
      exit 2
      ;;
    *)
      echo "Role '$role' requires LocalSource/OfficialPackage private Framework and producer RUNROOT." >&2
      exit 2
      ;;
  esac
fi

load_native_inputs "$platform"
case "$role" in
  desktop-host|desktop-package-build|desktop-publish|android-ci|ios-ci)
    # The common preparation owns its fresh sidecar path and actual project
    # fence. This host declares only a stable output profile, never a file read.
    phase_properties+=("-p:InnvtSdkBuildArtifactProfile=$platform")
    ;;
esac
if [ "$validate_only" = true ]; then
  # Input shape preflight only: no SDK/workload/provider/native admission.
  exit 0
fi
cd "$root"
exec bash "$root/scripts/bootstrap-owned-sdk.sh" phase "$plan" "${phase_properties[@]}" ${host_properties[@]+"${host_properties[@]}"}
