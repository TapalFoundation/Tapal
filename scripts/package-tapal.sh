#!/usr/bin/env bash
set -euo pipefail

channel="${1:-alpha}"
rid="${2:-osx-arm64}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
output="$root/artifacts/$channel/$rid"
publish_dir="$output/publish"
temporary_publish_dir=""
publish_stage_root="${TAPAL_PACKAGE_STAGING_ROOT:-${TMPDIR:-/tmp}}"
build_output="$root/src/Tapal.Platform.Desktop/bin/Release/net10.0/$rid"
app_name="Tapal"
published_executable_name="Tapal"
executable_name="Tapal"
bundle_id="${TAPAL_MACOS_BUNDLE_ID:-com.cyberion.tapal}"
version="${TAPAL_VERSION:-0.3.0}"
publish_mode="self-contained RID publish"
avalonia_native_version="${TAPAL_AVALONIA_NATIVE_VERSION:-}"
native_runtime_state="NuGet Avalonia.Native runtime"
notification_runtime_state="not packaged"

if [[ -z "${TAPAL_PACKAGE_STAGING_ROOT:-}" && "$(uname -s)" == "Darwin" && -d /private/tmp ]]; then
  publish_stage_root="/private/tmp"
fi

cleanup_publish_stage() {
  if [[ -n "$temporary_publish_dir" && -d "$temporary_publish_dir" ]]; then
    rm -rf "$temporary_publish_dir"
  fi
}
trap cleanup_publish_stage EXIT

if [[ -z "$avalonia_native_version" && -f "$root/Directory.Packages.props" ]]; then
  avalonia_native_version="$(
    sed -n 's/.*PackageVersion Include="Avalonia" Version="\([^"]*\)".*/\1/p' "$root/Directory.Packages.props" |
      head -1
  )"
fi

avalonia_native_version="${avalonia_native_version:-11.3.16}"
default_patched_avalonia_native="$root/artifacts/native/avalonia/$avalonia_native_version/libAvaloniaNative.dylib"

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
  osx-arm64|osx-x64|win-x64|linux-x64|linux-arm64)
    ;;
  *)
    echo "Unknown runtime identifier: $rid" >&2
    exit 2
    ;;
esac

rm -rf "$output"
mkdir -p "$publish_dir"

if [[ "${TAPAL_PACKAGE_USE_BUILD_OUTPUT:-0}" == "1" ]]; then
  if [[ ! -x "$build_output/$published_executable_name" ]]; then
    echo "RID-specific build output is missing $build_output/$published_executable_name." >&2
    echo "Run: dotnet build src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj --no-restore -c Release -r $rid --self-contained true --nologo" >&2
    exit 2
  fi

  cp -R "$build_output/." "$publish_dir/"
  publish_mode="self-contained RID local build output"
else
  temporary_publish_dir="$(mktemp -d "$publish_stage_root/tapal-publish.XXXXXX")"
  publish_args=(
    "$root/src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj"
    --configuration Release
    --runtime "$rid"
    --self-contained true
    --output "$temporary_publish_dir"
    --disable-build-servers
    -maxcpucount:1
    -p:UseSharedCompilation=false
  )

  if [[ "${TAPAL_PACKAGE_NO_RESTORE:-0}" == "1" ]]; then
    publish_args+=(--no-restore)
  fi

  if [[ -n "${TAPAL_GMAIL_OAUTH_CLIENT_ID:-}" ]]; then
    publish_args+=("-p:TapalGmailOAuthClientId=$TAPAL_GMAIL_OAUTH_CLIENT_ID")
  fi
  if [[ -n "${TAPAL_MICROSOFT_OAUTH_CLIENT_ID:-}" ]]; then
    publish_args+=("-p:TapalMicrosoftOAuthClientId=$TAPAL_MICROSOFT_OAUTH_CLIENT_ID")
  fi
  if [[ -n "${TAPAL_MICROSOFT_OAUTH_TENANT:-}" ]]; then
    publish_args+=("-p:TapalMicrosoftOAuthTenant=$TAPAL_MICROSOFT_OAUTH_TENANT")
  fi

  dotnet publish "${publish_args[@]}"
  cp -R "$temporary_publish_dir/." "$publish_dir/"
  rm -rf "$temporary_publish_dir"
  temporary_publish_dir=""
  publish_mode="self-contained RID publish with isolated staging"
fi

write_packaging_notes() {
  local note_path="$1"
  local artifact="$2"
  local signing_state="$3"

  cat > "$note_path" <<NOTES
Tapal package output

Channel: $channel
Runtime identifier: $rid
Artifact: $artifact
Publish mode: $publish_mode
Signing: $signing_state
Avalonia Native: $native_runtime_state
macOS notifications: $notification_runtime_state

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
}

package_macos() {
  local app_root="$output/$app_name.app"
  local contents="$app_root/Contents"
  local macos="$contents/MacOS"
  local resources="$contents/Resources"
  local dmg_stage="$output/dmg-stage"
  local dmg_path="$output/$app_name-$channel-$rid.dmg"
  local signing_state="ad-hoc signed local fallback"

  mkdir -p "$macos" "$resources"
  cp -R "$publish_dir/." "$macos/"
  if [[ -x "$macos/$published_executable_name" ]]; then
    mv "$macos/$published_executable_name" "$macos/$executable_name"
  fi
  if [[ -n "${TAPAL_MACOS_AVALONIA_NATIVE_DYLIB:-}" ]]; then
    if [[ ! -f "$TAPAL_MACOS_AVALONIA_NATIVE_DYLIB" ]]; then
      echo "TAPAL_MACOS_AVALONIA_NATIVE_DYLIB does not exist: $TAPAL_MACOS_AVALONIA_NATIVE_DYLIB" >&2
      exit 2
    fi

    cp "$TAPAL_MACOS_AVALONIA_NATIVE_DYLIB" "$macos/libAvaloniaNative.dylib"
    native_runtime_state="patched Avalonia.Native from TAPAL_MACOS_AVALONIA_NATIVE_DYLIB"
  elif [[ -f "$default_patched_avalonia_native" ]]; then
    cp "$default_patched_avalonia_native" "$macos/libAvaloniaNative.dylib"
    native_runtime_state="patched Avalonia.Native $avalonia_native_version"
  fi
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
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>$version</string>
  <key>CFBundleVersion</key>
  <string>$version</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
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

  xattr -cr "$app_root" 2>/dev/null || true

  if [[ -n "${TAPAL_MACOS_CODESIGN_IDENTITY:-}" ]]; then
    codesign \
      --deep \
      --force \
      --options runtime \
      --timestamp \
      --sign "$TAPAL_MACOS_CODESIGN_IDENTITY" \
      "$app_root"
    signing_state="codesigned"
  else
    codesign \
      --deep \
      --force \
      --sign - \
      "$app_root"
  fi

  if [[ "${TAPAL_PACKAGE_SKIP_DMG:-0}" == "1" ]]; then
    signing_state="$signing_state, DMG skipped for local app-bundle smoke"
    write_packaging_notes "$output/PACKAGING-NOTES.txt" "$app_root" "$signing_state"
    echo "Created macOS app bundle: $app_root"
    echo "Skipped macOS DMG because TAPAL_PACKAGE_SKIP_DMG=1"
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
    xcrun notarytool submit "$dmg_path" \
      --apple-id "$TAPAL_APPLE_ID" \
      --team-id "$TAPAL_APPLE_TEAM_ID" \
      --password "$TAPAL_APPLE_APP_PASSWORD" \
      --wait
    xcrun stapler staple "$dmg_path"
    signing_state="$signing_state, notarized and stapled"
  fi

  write_packaging_notes "$output/PACKAGING-NOTES.txt" "$dmg_path" "$signing_state"
  echo "Created macOS app bundle: $app_root"
  echo "Created macOS DMG: $dmg_path"
}

case "$rid" in
  osx-arm64|osx-x64)
    package_macos
    ;;
  *)
    write_packaging_notes "$output/PACKAGING-NOTES.txt" "$publish_dir" "unsigned publish output"
    echo "Published Tapal to $publish_dir"
    ;;
esac
