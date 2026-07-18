#!/usr/bin/env bash
set -euo pipefail

dmg_path="${1:-}"

if [[ -z "$dmg_path" ]]; then
  echo "Usage: scripts/verify-macos-dmg.sh <path-to-dmg>" >&2
  exit 2
fi

if [[ ! -f "$dmg_path" ]]; then
  echo "DMG not found: $dmg_path" >&2
  exit 2
fi

mount_root="${TMPDIR:-/tmp}/tapal-dmg-verify-$$"
mount_point="$mount_root/Tapal"

cleanup() {
  hdiutil detach "$mount_point" -quiet >/dev/null 2>&1 || true
  rm -rf "$mount_root"
}
trap cleanup EXIT

mkdir -p "$mount_point"
hdiutil attach "$dmg_path" -mountpoint "$mount_point" -nobrowse -quiet

app_root="$mount_point/Tapal.app"
executable="$app_root/Contents/MacOS/Tapal"
notification_bridge="$app_root/Contents/MacOS/libTapalNotifications.dylib"
info_plist="$app_root/Contents/Info.plist"

[[ -d "$app_root" ]] || { echo "Tapal.app is missing from DMG" >&2; exit 1; }
[[ -f "$info_plist" ]] || { echo "Info.plist is missing" >&2; exit 1; }
[[ -x "$executable" ]] || { echo "Tapal executable is missing or not executable" >&2; exit 1; }
[[ -f "$notification_bridge" ]] || { echo "Tapal native notification bridge is missing" >&2; exit 1; }
[[ -e "$mount_point/Applications" ]] || { echo "Applications shortcut is missing" >&2; exit 1; }

if command -v plutil >/dev/null 2>&1; then
  plutil -lint "$info_plist" >/dev/null
  quarantine_enabled="$(plutil -extract LSFileQuarantineEnabled raw -o - "$info_plist")"
  [[ "$quarantine_enabled" == "true" ]] || {
    echo "Tapal.app must enable Launch Services file quarantine" >&2
    exit 1
  }
fi

if [[ "${TAPAL_VERIFY_SIGNING:-0}" == "1" ]]; then
  codesign --verify --deep --strict --verbose=2 "$app_root"
  spctl --assess --type execute --verbose "$app_root"
else
  echo "Signing verification skipped: set TAPAL_VERIFY_SIGNING=1 for codesign and spctl checks."
fi

echo "Verified Tapal macOS DMG: $dmg_path"
