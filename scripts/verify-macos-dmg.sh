#!/usr/bin/env bash
set -euo pipefail

channel="${1:-}"
dmg_path="${2:-}"
application_extent="${3:-full}"

if [[ $# -lt 2 || $# -gt 3 ]]; then
  echo "Usage: scripts/verify-macos-dmg.sh <alpha|beta|stable> <path-to-dmg> [full|mail-receive-preview|task-journal-preview]" >&2
  exit 2
fi

case "$channel" in
  alpha|beta|stable)
    ;;
  *)
    echo "Verification channel must be alpha, beta, or stable." >&2
    exit 2
    ;;
esac

case "$application_extent" in
  full|mail-receive-preview|task-journal-preview) ;;
  *) echo "Unknown application extent." >&2; exit 2 ;;
esac

if [[ ! -f "$dmg_path" || -L "$dmg_path" ]]; then
  echo "DMG must be an existing regular file." >&2
  exit 2
fi

if ! mount_root="$(mktemp -d "${TMPDIR:-/tmp}/tapal-dmg-verify.XXXXXX" 2>/dev/null)"; then
  echo "DMG verification mount preparation failed." >&2
  exit 1
fi
mount_point="$mount_root/Tapal"

cleanup() {
  hdiutil detach "$mount_point" -quiet >/dev/null 2>&1 || true
  rm -rf "$mount_root" >/dev/null 2>&1 || true
}
trap cleanup EXIT

if ! mkdir -p "$mount_point" >/dev/null 2>&1; then
  echo "DMG verification mount preparation failed." >&2
  exit 1
fi
if ! hdiutil attach "$dmg_path" -mountpoint "$mount_point" -nobrowse -quiet >/dev/null 2>&1; then
  echo "DMG could not be mounted." >&2
  exit 1
fi

app_root="$mount_point/Tapal.app"
executable="$app_root/Contents/MacOS/Tapal"
notification_bridge="$app_root/Contents/MacOS/libTapalNotifications.dylib"
info_plist="$app_root/Contents/Info.plist"

[[ -d "$app_root" && ! -L "$app_root" ]] || { echo "Tapal.app must be a real directory in the DMG" >&2; exit 1; }
[[ -d "$app_root/Contents" && ! -L "$app_root/Contents" ]] || { echo "App Contents must be a real directory in the DMG" >&2; exit 1; }
[[ -d "$app_root/Contents/MacOS" && ! -L "$app_root/Contents/MacOS" ]] || { echo "App MacOS must be a real directory in the DMG" >&2; exit 1; }
[[ -f "$info_plist" && ! -L "$info_plist" ]] || { echo "Info.plist must be a regular file in the DMG" >&2; exit 1; }
[[ -f "$executable" && ! -L "$executable" && -x "$executable" ]] || { echo "Tapal executable must be a regular executable file in the DMG" >&2; exit 1; }
[[ -f "$notification_bridge" && ! -L "$notification_bridge" ]] || { echo "Tapal native notification bridge must be a regular file in the DMG" >&2; exit 1; }
[[ -L "$mount_point/Applications" && "$(readlink "$mount_point/Applications")" == "/Applications" ]] || {
  echo "Applications shortcut must point exactly to /Applications" >&2
  exit 1
}

if ! command -v plutil >/dev/null 2>&1; then
  echo "Info.plist validation is unavailable." >&2
  exit 1
fi
if ! plutil -lint "$info_plist" >/dev/null 2>&1; then
  echo "Info.plist validation failed." >&2
  exit 1
fi
if ! packaged_channel="$(plutil -extract TapalReleaseChannel raw -o - "$info_plist" 2>/dev/null)"; then
  echo "Package release channel could not be read." >&2
  exit 1
fi
if [[ "$packaged_channel" != "$channel" ]]; then
  echo "Requested verification channel does not match the package release channel." >&2
  exit 1
fi
extent_stamp="$app_root/Contents/MacOS/tapal-application-extent.txt"
if [[ ! -f "$extent_stamp" || -L "$extent_stamp" ]] ||
   ! cmp -s "$extent_stamp" <(printf '%s\n' "$application_extent"); then
  echo "Requested application extent does not match the regular packaged selection." >&2
  exit 1
fi
if ! quarantine_enabled="$(plutil -extract LSFileQuarantineEnabled raw -o - "$info_plist" 2>/dev/null)"; then
  echo "Info.plist quarantine declaration could not be read." >&2
  exit 1
fi
[[ "$quarantine_enabled" == "true" ]] || {
  echo "Tapal.app must enable Launch Services file quarantine" >&2
  exit 1
}

case "$channel" in
  alpha)
    echo "Verified alpha DMG structure for local use only; signing and notarization were not checked."
    ;;
  beta|stable)
    if [[ -z "${TAPAL_MACOS_BUNDLE_ID:-}" || -z "${TAPAL_APPLE_TEAM_ID:-}" ]]; then
      echo "Beta/stable DMG verification requires the approved bundle ID and Apple team ID." >&2
      exit 2
    fi
    if ! packaged_bundle_id="$(plutil -extract CFBundleIdentifier raw -o - "$info_plist" 2>/dev/null)" ||
       [[ "$packaged_bundle_id" != "$TAPAL_MACOS_BUNDLE_ID" ]]; then
      echo "Package bundle ID does not match the approved expected ID." >&2
      exit 1
    fi
    if ! codesign --verify --deep --strict --verbose=2 "$app_root" >/dev/null 2>&1; then
      echo "App signature verification failed." >&2
      exit 1
    fi
    if ! signature_details="$(codesign -dv --verbose=4 "$app_root" 2>&1)" ||
       ! grep -Fxq "TeamIdentifier=$TAPAL_APPLE_TEAM_ID" <<< "$signature_details" ||
       ! grep -Fxq "Identifier=$TAPAL_MACOS_BUNDLE_ID" <<< "$signature_details" ||
       ! grep -Fq "Authority=Developer ID Application:" <<< "$signature_details"; then
      echo "Package signature does not match the approved Developer ID team and bundle ID." >&2
      exit 1
    fi
    if ! spctl --assess --type execute --verbose "$app_root" >/dev/null 2>&1; then
      echo "Gatekeeper assessment failed." >&2
      exit 1
    fi
    if ! xcrun stapler validate "$dmg_path" >/dev/null 2>&1; then
      echo "Stapled DMG notarization validation failed." >&2
      exit 1
    fi
    echo "Verified $channel DMG structure, app signature, Gatekeeper assessment, and stapled notarization ticket."
    ;;
esac
