#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
library_path="${1:-$root/artifacts/native/notifications/osx-arm64/libTapalNotifications.dylib}"
probe_source="$root/tests/integration/Tapal.IntegrationTests/Native/macos-notification-bridge-probe.c"
probe_app="${TMPDIR:-/tmp}/TapalNotificationProbe-$$.app"
probe_binary="$probe_app/Contents/MacOS/TapalNotificationProbe"

cleanup() {
  rm -rf "$probe_app"
}
trap cleanup EXIT

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "The macOS notification bridge smoke must run on macOS." >&2
  exit 2
fi

if [[ ! -f "$library_path" ]]; then
  echo "Notification bridge not found: $library_path" >&2
  exit 2
fi

mkdir -p "$probe_app/Contents/MacOS"
cat > "$probe_app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key>
  <string>TapalNotificationProbe</string>
  <key>CFBundleIdentifier</key>
  <string>local.tapal.notification-probe</string>
  <key>CFBundleName</key>
  <string>Tapal Notification Probe</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>1.0</string>
  <key>CFBundleVersion</key>
  <string>1</string>
</dict>
</plist>
PLIST

clang -Wall -Wextra -Werror -o "$probe_binary" "$probe_source"
codesign --force --sign - "$probe_app"
codesign --verify --strict "$library_path"
"$probe_binary" "$library_path"
