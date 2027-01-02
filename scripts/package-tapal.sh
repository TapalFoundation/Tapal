#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal Foundation contributors.
# Modified 2026-10-06: join current native source custody and one App export table.
set -euo pipefail

channel="${1:-alpha}"
rid="${2:-osx-arm64}"
application_extent="${3:-full}"
preview_package_label="Receive-preview"
if [[ $# -gt 3 ]]; then
  echo "Usage: scripts/package-tapal.sh [channel] [rid] [full|mail-receive-preview|task-journal-preview]" >&2
  exit 2
fi
case "$application_extent" in
  full) ;;
  mail-receive-preview)
    case "$rid" in osx-arm64|osx-x64) ;; *) echo "The receive preview package is currently macOS-only." >&2; exit 2;; esac
    ;;
  task-journal-preview)
    case "$rid" in osx-arm64|osx-x64) ;; *) echo "The Task/Journal preview package is currently macOS-only." >&2; exit 2;; esac
    preview_package_label="Task/Journal-preview"
    ;;
  *) echo "Unknown application extent." >&2; exit 2 ;;
esac
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
channel_dir="$root/artifacts/$channel"
final_output="$channel_dir/$rid"
case "$application_extent" in
  mail-receive-preview|task-journal-preview) final_output="$final_output-$application_extent" ;;
esac
output=""
publish_dir=""
package_stage=""
previous_output=""
package_published=0
temporary_publish_dir=""
publish_stage_root="${TAPAL_PACKAGE_STAGING_ROOT:-${TMPDIR:-/tmp}}"
build_output=""
phase_receipt=""
app_name="Tapal"
published_executable_name="Tapal"
executable_name="Tapal"
bundle_id="${TAPAL_MACOS_BUNDLE_ID:-}"
codesign_identity="${TAPAL_MACOS_CODESIGN_IDENTITY:-${TAPAL_CODESIGN_IDENTITY:-}}"
version="${TAPAL_VERSION:-0.5.8}"
macos_minimum="${TAPAL_SOURCE_MAC_MINIMUM:-}"
macos_minimum_properties=()
publish_mode="self-contained RID publish"
avalonia_native_version="${TAPAL_AVALONIA_NATIVE_VERSION:-}"
native_runtime_state="NuGet Avalonia.Native runtime"
notification_runtime_state="not packaged"
preview_version_properties=()
preview_version_requirements=()
if [[ "$application_extent" != "full" ]]; then
  # Preview milestones require one canonical numeric macOS/.NET version.
  # Channel supplies the prerelease label; it never enters numeric metadata.
  if [[ -z "${TAPAL_VERSION:-}" || ! "$version" =~ ^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$ ]]; then
    echo "$preview_package_label packaging requires explicit TAPAL_VERSION=major.minor.patch with canonical numeric components." >&2
    exit 2
  fi
  IFS=. read -r preview_major preview_minor preview_patch <<< "$version"
  if (( preview_major > 65534 || preview_minor > 65534 || preview_patch > 65534 )); then
    echo "Preview version components must fit the existing .NET assembly/file version metadata." >&2
    exit 2
  fi
  preview_release_label="$version"
  if [[ "$channel" != "stable" ]]; then preview_release_label="$version-$channel"; fi
  preview_version_values=("Version=$preview_release_label" "AppDisplayVersion=$version"
                         "AssemblyVersion=$version.0" "FileVersion=$version.0"
                         "InformationalVersion=$preview_release_label")
  for preview_version_value in "${preview_version_values[@]}"; do
    preview_version_properties+=("-p:$preview_version_value")
    preview_version_requirements+=(--require-property "$preview_version_value")
  done
fi

if [[ -z "${TAPAL_PACKAGE_STAGING_ROOT:-}" && "$(uname -s)" == "Darwin" && -d /private/tmp ]]; then
  publish_stage_root="/private/tmp"
fi

cleanup_package_stages() {
  if [[ -n "$temporary_publish_dir" && -d "$temporary_publish_dir" ]]; then
    rm -rf "$temporary_publish_dir" ||
      echo "Temporary publish stage retained at $temporary_publish_dir" >&2
  fi
  local restore_failed=0
  if [[ "$package_published" == "0" && -n "$previous_output" && -d "$previous_output" ]]; then
    if [[ ! -e "$final_output" && ! -L "$final_output" ]]; then
      local previous_name="${previous_output##*/}"
      if mv -n "$previous_output" "$final_output"; then
        if [[ -d "$previous_output" ]]; then
          restore_failed=1
        elif [[ -d "$final_output/$previous_name" ]]; then
          previous_output="$final_output/$previous_name"
          restore_failed=1
        fi
      else
        restore_failed=1
      fi
    else
      echo "Previous package retained for manual recovery at $previous_output" >&2
    fi
  fi
  if [[ "$restore_failed" == "1" ]]; then
    echo "Previous package retained for manual recovery at $previous_output" >&2
    echo "Complete package stage retained at $package_stage" >&2
  elif [[ -n "$package_stage" && -d "$package_stage" ]]; then
    rm -rf "$package_stage" ||
      echo "Package stage retained at $package_stage" >&2
  fi
}
trap cleanup_package_stages EXIT

# The original macOS facade asks the sole App native table for its current
# canonical default. Linux/Windows publish routes do not select native tooling.
default_patched_avalonia_native=""
case "$rid" in
  osx-arm64|osx-x64)
    default_patched_avalonia_native="$(bash "$root/scripts/native/build-patched-avalonia-native.sh" --print-source-policy defaultDylib)"
    native_version_directory="${default_patched_avalonia_native%/*}"
    avalonia_native_version="${native_version_directory##*/}"
    ;;
esac

export DOTNET_CLI_TELEMETRY_OPTOUT="${DOTNET_CLI_TELEMETRY_OPTOUT:-1}"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE="${DOTNET_SKIP_FIRST_TIME_EXPERIENCE:-1}"
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="${DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE:-1}"
export AVALONIA_TELEMETRY_OPTOUT="${AVALONIA_TELEMETRY_OPTOUT:-1}"

case "$channel" in
  alpha|beta|stable)
    ;;
  *)
    echo "Unknown release channel: $channel" >&2
    exit 2
    ;;
esac

case "$rid" in
  osx-arm64|osx-x64|win-x64|win-arm64|linux-x64|linux-arm64)
    ;;
  *)
    echo "Unknown runtime identifier: $rid" >&2
    exit 2
    ;;
esac

# Linux is retained as a local development publish path, not a beta/stable
# distribution target. Reject unsupported channels before creating output.
case "$rid" in
  linux-x64|linux-arm64)
    if [[ "$channel" != "alpha" ]]; then
      echo "Linux packages are development-only; beta/stable channels are not in the current release scope." >&2
      exit 2
    fi
    ;;
esac

# Windows currently has only an unsigned loose publish route. A certificate
# path alone cannot turn it into an approved installer or MSIX release.
case "$rid" in
  win-x64|win-arm64)
    if [[ "$channel" != "alpha" ]]; then
      echo "Windows beta/stable packaging is held until an approved identity and signed installer or MSIX route exist; this script only creates unsigned local alpha publish output." >&2
      exit 2
    fi
    published_executable_name="Tapal.exe"
    ;;
esac

case "$rid" in
  osx-arm64|osx-x64)
    # These values are written directly into XML; admit only bundle-safe
    # release metadata before doing any publish work.
    if [[ -z "$bundle_id" ]]; then
      echo "TAPAL_MACOS_BUNDLE_ID is required for macOS packaging; supply an owner-approved bundle identifier." >&2
      exit 2
    fi
    if [[ ! "$bundle_id" =~ ^[A-Za-z0-9][A-Za-z0-9-]*(\.[A-Za-z0-9][A-Za-z0-9-]*)+$ ]]; then
      echo "TAPAL_MACOS_BUNDLE_ID must be a dotted bundle identifier using letters, digits, and hyphens." >&2
      exit 2
    fi
    if [[ ! "$version" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]]; then
      echo "TAPAL_VERSION must contain one to three numeric components for macOS bundle metadata." >&2
      exit 2
    fi
    # This existing operand selects the helper target in the same SDK phase
    # and is also the package launch minimum. The actual input guard compares
    # it with the selected shared engine policy before helper compilation.
    if [[ ! "$macos_minimum" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]]; then
      echo "Supply TAPAL_SOURCE_MAC_MINIMUM matching the selected macOS phase and actual engine inputs." >&2
      exit 2
    fi
    macos_minimum_properties+=(--require-property "TapalSourceMacMinimumVersion=$macos_minimum")
    if [[ "$channel" != "alpha" ]]; then
      if [[ -z "$codesign_identity" || "$codesign_identity" == "-" ||
            -z "${TAPAL_APPLE_ID:-}" || -z "${TAPAL_APPLE_TEAM_ID:-}" ||
            -z "${TAPAL_APPLE_APP_PASSWORD:-}" ]]; then
        echo "Beta/stable macOS packages require a Developer ID signing identity and complete notarization credentials." >&2
        exit 2
      fi
      if [[ "${TAPAL_PACKAGE_SKIP_DMG:-0}" == "1" || "${TAPAL_PACKAGE_USE_BUILD_OUTPUT:-0}" == "1" ]]; then
        echo "Beta/stable macOS packages require a notarized DMG built from an isolated RID publish." >&2
        exit 2
      fi
    fi
    ;;
esac

# An external --no-restore publish cannot borrow an earlier preparation after
# its locks are released. The ordinary route restores and publishes together.
if [[ "${TAPAL_PACKAGE_NO_RESTORE:-0}" == "1" ]]; then
  echo "TAPAL_PACKAGE_NO_RESTORE cannot prove a matching prepared tuple; use the ordinary restore/publish phase." >&2
  exit 2
fi
if [[ "${TAPAL_PACKAGE_USE_BUILD_OUTPUT:-0}" == "1" ]]; then
  if [[ -z "${TAPAL_PACKAGE_PHASE_RECEIPT:-}" ]]; then
    echo "Build-output packaging requires the genuine desktop-package-build phase receipt in TAPAL_PACKAGE_PHASE_RECEIPT." >&2
    exit 2
  fi
  phase_receipt="$TAPAL_PACKAGE_PHASE_RECEIPT"
  build_output="$(bash "$root/scripts/bootstrap-owned-sdk.sh" phase-output \
    "$TAPAL_PACKAGE_PHASE_RECEIPT" desktop output --expect output:directory \
    --require-property Configuration=Release --require-property "RuntimeIdentifier=$rid" \
    --require-property SelfContained=true \
    ${macos_minimum_properties[@]+"${macos_minimum_properties[@]}"} \
    ${preview_version_requirements[@]+"${preview_version_requirements[@]}"})"
  if [[ ! -x "$build_output/$published_executable_name" ]]; then
    echo "The evaluated self-contained build output is missing $published_executable_name: $build_output" >&2
    exit 2
  fi
fi

mkdir -p "$channel_dir"
if [[ -L "$final_output" || ( -e "$final_output" && ! -d "$final_output" ) ]]; then
  echo "Package output is not an owned directory: $final_output" >&2
  exit 2
fi
package_stage="$(mktemp -d "$channel_dir/.${rid}.stage.XXXXXX")"
output="$package_stage"
publish_dir="$output/publish"
mkdir -p "$publish_dir"

if [[ "${TAPAL_PACKAGE_USE_BUILD_OUTPUT:-0}" == "1" ]]; then
  cp -R "$build_output/." "$publish_dir/"
  rm -rf "$publish_dir/publish"
  publish_mode="self-contained RID local build output"
else
  temporary_publish_dir="$(mktemp -d "$publish_stage_root/tapal-publish.XXXXXX")"
  publish_properties=("-p:PublishDir=$temporary_publish_dir/")
  publish_properties+=( ${preview_version_properties[@]+"${preview_version_properties[@]}"} )
  if [[ -n "${TAPAL_GMAIL_OAUTH_CLIENT_ID:-}" ]]; then
    publish_properties+=("-p:TapalGmailOAuthClientId=$TAPAL_GMAIL_OAUTH_CLIENT_ID")
  fi
  if [[ -n "${TAPAL_MICROSOFT_OAUTH_CLIENT_ID:-}" ]]; then
    publish_properties+=("-p:TapalMicrosoftOAuthClientId=$TAPAL_MICROSOFT_OAUTH_CLIENT_ID")
  fi
  if [[ -n "${TAPAL_MICROSOFT_OAUTH_TENANT:-}" ]]; then
    publish_properties+=("-p:TapalMicrosoftOAuthTenant=$TAPAL_MICROSOFT_OAUTH_TENANT")
  fi
  # One isolated Core/source-feed preparation and the same Release/RID/native
  # operands cover restore and publish. Signing and stage publication stay below.
  phase_receipt="$package_stage/prepared-desktop-publish.actual.json"
  TAPAL_CHECK_CONFIGURATION=Release TAPAL_DESKTOP_RID="$rid" \
    bash "$root/scripts/tapal-sdk-phase.sh" desktop-publish "${publish_properties[@]}" >"$phase_receipt"
  # Validate this exact selected Publish command before copying its output.
  bash "$root/scripts/bootstrap-owned-sdk.sh" phase-output \
    "$phase_receipt" desktop output --expect output:directory \
    --require-property Configuration=Release --require-property "RuntimeIdentifier=$rid" \
    --require-property SelfContained=true --require-property "PublishDir=$temporary_publish_dir/" \
    ${macos_minimum_properties[@]+"${macos_minimum_properties[@]}"} \
    ${preview_version_requirements[@]+"${preview_version_requirements[@]}"} >/dev/null
  cp -R "$temporary_publish_dir/." "$publish_dir/"
  rm -rf "$temporary_publish_dir"
  temporary_publish_dir=""
  publish_mode="self-contained RID publish with isolated staging"
fi

"$root/scripts/check-shipping-assemblies.sh" "$publish_dir"

# The diagnostics policy check does not prove that a usable RID payload was
# produced. In particular, an empty local build copy can otherwise become the
# new non-macOS package without any later command noticing.
for required_file in "$published_executable_name" Tapal.dll Tapal.deps.json Tapal.runtimeconfig.json; do
  if [[ ! -f "$publish_dir/$required_file" || -L "$publish_dir/$required_file" ]]; then
    echo "RID publish output is missing a regular $required_file: $publish_dir" >&2
    exit 2
  fi
done
"$root/scripts/check-package-notices.sh" "$publish_dir" "$phase_receipt" "$rid"

write_packaging_notes() {
  local note_path="$1"
  local artifact="$2"
  local signing_state="$3"

  cat > "$note_path" <<NOTES
Tapal package output

Channel: $channel
Runtime identifier: $rid
Application extent: $application_extent
Artifact: $artifact
Publish mode: $publish_mode
Signing: $signing_state
Avalonia Native: $native_runtime_state
macOS notifications: $notification_runtime_state

License materials: LICENSE, NOTICE, and the THIRD_PARTY_NOTICES directory
(SQLCipher, BouncyCastle.Cryptography, and SkiaSharp notices) are in publish/
for Windows/Linux packages and Tapal.app/Contents/Resources/ for macOS app
bundles and DMGs.

macOS signing/notarization uses these optional environment variables:

- TAPAL_MACOS_CODESIGN_IDENTITY
- TAPAL_APPLE_ID
- TAPAL_APPLE_TEAM_ID
- TAPAL_APPLE_APP_PASSWORD

Native Gmail/Microsoft sign-in client IDs are non-secret public-client
configuration. When supplied during publish, the package script embeds them in
the signed provider assembly so Finder-launched apps can authorize accounts:

- TAPAL_GMAIL_OAUTH_CLIENT_ID
- TAPAL_MICROSOFT_OAUTH_CLIENT_ID
- TAPAL_MICROSOFT_OAUTH_TENANT

Ad-hoc signed alpha DMGs are for local development only. Beta/stable releases
must be Developer ID signed, notarized, stapled, and verified before
distribution.
NOTES
  if [[ "$application_extent" != "full" ]]; then
    cat >> "$note_path" <<NOTES

Declared preview metadata:
- Release label: $preview_release_label
- macOS bundle and application display version: $version
- .NET assembly and file version: $version.0

Packaging and signing alone do not qualify personal use. Before entering
personal accounts or data, record successful acceptance of all eight Mac pilot
safeguards in the sole Tapal ongoing-goal checklist, including consistent backup,
isolated restore, key continuity, migration and the bounded receive/read workflow.
This script creates package artifacts; installation and user-data migration are
separate operations. Keep existing profile files and Keychain bindings outside
app-bundle replacement. Never overwrite newer user data with an older safety copy.
The existing output publisher may replace earlier generated package artifacts;
these outputs are not immutable retained preview milestones.
NOTES
    if [[ "$application_extent" == "task-journal-preview" ]]; then
      cat >> "$note_path" <<NOTES

Synthetic Task/Journal facet: only the original local Task and Journal capability
is added to the restricted preview. Broad PIM, provider changes, AI, helpers and
native integrations remain paused. Device reminder APIs are intentionally not
called for local Save/status/delete; this is not native reconciliation or delivery.
Launch only through the matching restricted preview launcher with its fresh,
existing isolated TAPAL_HOME. Default/installed profiles and helper stdio are
refused. A new stamp or this package alone is not personal-data or runtime proof.
NOTES
    fi
  fi
}

package_macos() {
  local app_root="$output/$app_name.app"
  local contents="$app_root/Contents"
  local macos="$contents/MacOS"
  local resources="$contents/Resources"
  local dmg_stage="$output/dmg-stage"
  local app_zip_path="$output/$app_name-$version-$rid.app.zip"
  local dmg_path="$output/$app_name-$channel-$rid.dmg"
  local signing_state="ad-hoc signed local fallback"

  mkdir -p "$macos" "$resources"
  cp -R "$publish_dir/." "$macos/"
  mv "$macos/LICENSE" "$macos/NOTICE" "$resources/"
  mv "$macos/THIRD_PARTY_NOTICES" "$resources/"
  "$root/scripts/check-package-notices.sh" "$resources" "$phase_receipt" "$rid"
  if [[ -x "$macos/$published_executable_name" ]]; then
    mv "$macos/$published_executable_name" "$macos/$executable_name"
  fi
  # This bounded selection travels with Finder launches and is sealed by the
  # original later bundle signing. It does not select or isolate a data profile.
  printf '%s\n' "$application_extent" > "$macos/tapal-application-extent.txt"
  local native_candidate="${TAPAL_MACOS_AVALONIA_NATIVE_DYLIB:-$default_patched_avalonia_native}"
  if [[ ! -f "$native_candidate" || -L "$native_candidate" ]]; then
    echo "The current source-custody Avalonia Native artifact is required: $native_candidate" >&2
    echo "Run scripts/native/build-patched-avalonia-native.sh before packaging." >&2
    exit 2
  fi
  # Admission concerns the current original artifact, its retained source stage
  # and settled journal. The copied/signed bundle is a new artifact identity.
  bash "$root/scripts/native/build-patched-avalonia-native.sh" --validate-artifact "$native_candidate" "$rid"
  cp "$native_candidate" "$macos/libAvaloniaNative.dylib"
  native_runtime_state="patched Avalonia.Native $avalonia_native_version; current source custody admitted, runtime capability unverified"
  case "$rid" in
    osx-arm64) lipo -verify_arch arm64 "$macos/libAvaloniaNative.dylib" ;;
    osx-x64) lipo -verify_arch x86_64 "$macos/libAvaloniaNative.dylib" ;;
  esac
  local native_exports
  local native_required_exports
  native_exports="$(nm -gU "$macos/libAvaloniaNative.dylib")"
  native_required_exports="$(bash "$root/scripts/native/build-patched-avalonia-native.sh" --print-source-policy requiredExports)"
  while IFS= read -r native_required_export; do
    if ! grep -q " _${native_required_export}$" <<< "$native_exports"; then
      echo "Avalonia Native is missing required current product export: $native_required_export" >&2
      echo "Run scripts/native/build-patched-avalonia-native.sh before packaging." >&2
      exit 2
    fi
  done <<< "$native_required_exports"

  if [[ -d "$macos/runtimes" ]]; then
    find "$macos/runtimes" -mindepth 1 -maxdepth 1 ! -name "$rid" ! -name osx -exec rm -rf {} +
  fi
  chmod +x "$macos/$executable_name"

  local notification_bridge="$root/artifacts/native/notifications/$rid/libTapalNotifications.dylib"
  if [[ -n "${TAPAL_MACOS_NOTIFICATION_DYLIB:-}" ]]; then
    if [[ ! -f "$TAPAL_MACOS_NOTIFICATION_DYLIB" ]]; then
      echo "TAPAL_MACOS_NOTIFICATION_DYLIB does not exist: $TAPAL_MACOS_NOTIFICATION_DYLIB" >&2
      exit 2
    fi

    cp "$TAPAL_MACOS_NOTIFICATION_DYLIB" "$macos/libTapalNotifications.dylib"
    notification_runtime_state="app-owned UserNotifications bridge from TAPAL_MACOS_NOTIFICATION_DYLIB"
  else
    "$root/scripts/native/build-macos-notification-bridge.sh" "$rid"
    cp "$notification_bridge" "$macos/libTapalNotifications.dylib"
    notification_runtime_state="app-owned UserNotifications bridge"
  fi

  if [[ ! -f "$macos/tapal-soft.wav" ]]; then
    echo "The original Tapal notification tone is missing from the desktop publish output." >&2
    exit 2
  fi
  mv "$macos/tapal-soft.wav" "$resources/tapal-soft.wav"

  if [[ -f "$root/src/Tapal.UI/Assets/tapal-mark.svg" ]]; then
    cp "$root/src/Tapal.UI/Assets/tapal-mark.svg" "$resources/tapal-mark.svg"
  fi

  if [[ -f "$root/src/Tapal.UI/Assets/tapal.icns" ]]; then
    cp "$root/src/Tapal.UI/Assets/tapal.icns" "$resources/tapal.icns"
  fi

  if [[ -f "$root/src/Tapal.UI/Assets/tapal-bird.png" ]]; then
    cp "$root/src/Tapal.UI/Assets/tapal-bird.png" "$resources/tapal-bird.png"
  fi

  cat > "$contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key>
  <string>en</string>
  <key>CFBundleDisplayName</key>
  <string>$app_name</string>
  <key>CFBundleExecutable</key>
  <string>$executable_name</string>
  <key>CFBundleIconFile</key>
  <string>tapal</string>
  <key>CFBundleIdentifier</key>
  <string>$bundle_id</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>$app_name</string>
  <key>TapalReleaseChannel</key>
  <string>$channel</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>$version</string>
  <key>CFBundleVersion</key>
  <string>$version</string>
  <key>LSMinimumSystemVersion</key>
  <string>$macos_minimum</string>
  <key>LSFileQuarantineEnabled</key>
  <true/>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSSupportsAutomaticGraphicsSwitching</key>
  <true/>
  <key>NSPrincipalClass</key>
  <string>NSApplication</string>
</dict>
</plist>
PLIST

  plutil -lint "$contents/Info.plist" >/dev/null

  xattr -cr "$app_root" 2>/dev/null || true

  if [[ -n "$codesign_identity" && "$codesign_identity" != "-" ]]; then
    local entitlements_plist="${TAPAL_MACOS_ENTITLEMENTS_PLIST:-}"
    local generated_entitlements=""
    if [[ -n "$entitlements_plist" ]]; then
      if [[ ! -f "$entitlements_plist" || -L "$entitlements_plist" ]]; then
        echo "TAPAL_MACOS_ENTITLEMENTS_PLIST must refer to a regular plist file: $entitlements_plist" >&2
        exit 2
      fi
      plutil -lint "$entitlements_plist" >/dev/null
    elif [[ -n "${TAPAL_APPLE_TEAM_ID:-}" && -n "$bundle_id" ]]; then
      generated_entitlements="$(mktemp "$output/.tapal-entitlements.XXXXXX.plist")"
      cat > "$generated_entitlements" <<ENTITLEMENTS
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>keychain-access-groups</key>
  <array>
    <string>${TAPAL_APPLE_TEAM_ID}.${bundle_id}</string>
  </array>
</dict>
</plist>
ENTITLEMENTS
      plutil -lint "$generated_entitlements" >/dev/null
      entitlements_plist="$generated_entitlements"
    fi

    local -a sign_args=(--deep --force --options runtime --timestamp)
    if [[ -n "$entitlements_plist" ]]; then
      sign_args+=(--entitlements "$entitlements_plist")
    fi

    codesign "${sign_args[@]}" --sign "$codesign_identity" "$app_root"
    if [[ -n "$generated_entitlements" && -f "$generated_entitlements" ]]; then
      rm -f "$generated_entitlements"
    fi
    signing_state="codesigned"
  else
    codesign \
      --deep \
      --force \
      --sign - \
      "$app_root"
  fi

  if [[ "$channel" != "alpha" ]]; then
    codesign --verify --deep --strict --verbose=2 "$app_root"
    local signature_details
    signature_details="$(codesign -dv --verbose=4 "$app_root" 2>&1)"
    local developer_authority
    developer_authority="$(awk '/^Authority=Developer ID Application:/ { print; exit }' <<< "$signature_details")"
    if [[ -z "$developer_authority" ||
          "$developer_authority" != *" ($TAPAL_APPLE_TEAM_ID)" ]] ||
       ! grep -Fxq "TeamIdentifier=$TAPAL_APPLE_TEAM_ID" <<< "$signature_details" ||
       ! grep -Fxq "Identifier=$bundle_id" <<< "$signature_details"; then
      echo "Beta/stable macOS packages require a Developer ID Application signature for the configured Apple team and bundle ID." >&2
      exit 2
    fi
  fi

  if [[ "${TAPAL_PACKAGE_SKIP_APP_ZIP:-0}" != "1" ]]; then
    rm -f "$app_zip_path"
    # Preserve AppleDouble (__MACOSX) extended attributes and ad-hoc xattr signatures without stripping resource forks.
    ditto -c -k --sequesterRsrc --keepParent "$app_root" "$app_zip_path"
  fi

  if [[ "${TAPAL_PACKAGE_SKIP_DMG:-0}" == "1" ]]; then
    signing_state="$signing_state, DMG skipped for local app-bundle smoke"
    write_packaging_notes "$output/PACKAGING-NOTES.txt" "$final_output/$app_name.app" "$signing_state"
    return
  fi

  rm -rf "$dmg_stage"
  mkdir -p "$dmg_stage"
  cp -R "$app_root" "$dmg_stage/"
  ln -s /Applications "$dmg_stage/Applications"
  hdiutil create \
    -volname "$app_name" \
    -srcfolder "$dmg_stage" \
    -ov \
    -format UDZO \
    "$dmg_path"
  rm -rf "$dmg_stage"

  if [[ -n "${TAPAL_APPLE_ID:-}" && -n "${TAPAL_APPLE_TEAM_ID:-}" && -n "${TAPAL_APPLE_APP_PASSWORD:-}" ]]; then
    local notarization_response
    notarization_response="$(xcrun notarytool submit "$dmg_path" \
      --apple-id "$TAPAL_APPLE_ID" \
      --team-id "$TAPAL_APPLE_TEAM_ID" \
      --password "$TAPAL_APPLE_APP_PASSWORD" \
      --wait \
      --output-format json)"
    local notarization_status
    notarization_status="$(python3 -c 'import json, sys; print(json.load(sys.stdin).get("status", ""))' <<< "$notarization_response")"
    if [[ "$notarization_status" != "Accepted" ]]; then
      echo "macOS notarization did not return Accepted; the staged DMG was not published." >&2
      exit 2
    fi
    xcrun stapler staple "$dmg_path"
    if [[ "$channel" != "alpha" ]]; then
      xcrun stapler validate "$dmg_path"
    fi
    signing_state="$signing_state, notarized and stapled"
  fi

  write_packaging_notes "$output/PACKAGING-NOTES.txt" "$final_output/$app_name-$channel-$rid.dmg" "$signing_state"
}

publish_package_output() {
  # The stage and destination are siblings on the same filesystem. Leave the
  # prior package intact until all publish, native, signing and DMG work ends.
  if [[ -L "$final_output" || ( -e "$final_output" && ! -d "$final_output" ) ]]; then
    echo "Package output changed to a non-owned path before publication: $final_output" >&2
    return 2
  fi
  if [[ -d "$final_output" ]]; then
    previous_output="$(mktemp -d "$channel_dir/.${rid}.previous.XXXXXX")"
    rmdir "$previous_output"
    mv "$final_output" "$previous_output"
  fi
  if [[ -e "$final_output" || -L "$final_output" ]]; then
    echo "Package output was recreated during publication: $final_output" >&2
    return 2
  fi
  local stage_name="${package_stage##*/}"
  mv -n "$package_stage" "$final_output"
  if [[ -d "$package_stage" ]]; then
    echo "Package stage was not moved because the output changed: $final_output" >&2
    return 2
  fi
  # BSD/GNU mv can silently move a source directory *inside* a destination
  # directory created by another writer. Never call that nested stage a release.
  if [[ -d "$final_output/$stage_name" ]]; then
    package_stage="$final_output/$stage_name"
    echo "Package output was recreated while moving the stage: $final_output" >&2
    return 2
  fi
  package_stage=""
  package_published=1
  if [[ -n "$previous_output" ]]; then
    rm -rf "$previous_output"
    previous_output=""
  fi
}

case "$rid" in
  osx-arm64|osx-x64)
    package_macos
    ;;
  *)
    write_packaging_notes "$output/PACKAGING-NOTES.txt" "$final_output/publish" "unsigned publish output"
    ;;
esac

publish_package_output
case "$rid" in
  osx-arm64|osx-x64)
    echo "Created macOS app bundle: $final_output/$app_name.app"
    if [[ "${TAPAL_PACKAGE_SKIP_APP_ZIP:-0}" != "1" ]]; then
      echo "Created macOS app zip: $final_output/$app_name-$version-$rid.app.zip"
    fi
    if [[ "${TAPAL_PACKAGE_SKIP_DMG:-0}" == "1" ]]; then
      echo "Skipped macOS DMG because TAPAL_PACKAGE_SKIP_DMG=1"
    else
      echo "Created macOS DMG: $final_output/$app_name-$channel-$rid.dmg"
    fi
    ;;
  *)
    echo "Published Tapal to $final_output/publish"
    ;;
esac
