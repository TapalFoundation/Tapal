#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal contributors.
# Staged non-destructive Android Emulator smoke runner for Wave 65 (Coordinator-executed).
set -euo pipefail

APP_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
PACKAGE_ID="com.tapal.app"
AVD_NAME="${TAPAL_ANDROID_AVD:-Tapal_Resume_API36}"
EVIDENCE_DIR="${TAPAL_ANDROID_SMOKE_EVIDENCE_DIR:-$APP_ROOT/artifacts/wave65-mobile-smoke/android}"
APK_PATH="${1:-${TAPAL_ANDROID_APK_PATH:-}}"
ADB_BIN="${ADB_BIN:-$(command -v adb || echo "$HOME/Library/Android/sdk/platform-tools/adb")}"
EMULATOR_BIN="${EMULATOR_BIN:-$(command -v emulator || echo "$HOME/Library/Android/sdk/emulator/emulator")}"

if [ -z "$APK_PATH" ]; then
  APK_PATH="$(find "$APP_ROOT/src/Tapal.Platform.Android/bin" -type f \( -name "*Signed.apk" -o -name "*.apk" \) 2>/dev/null | head -n 1 || true)"
fi

if [ -z "$APK_PATH" ] || [ ! -f "$APK_PATH" ]; then
  echo "ERROR: Android .apk not found. Pass path as \$1 or build android-arm64 first." >&2
  exit 2
fi

if [ ! -x "$ADB_BIN" ]; then
  echo "ERROR: adb not found at $ADB_BIN" >&2
  exit 2
fi

mkdir -p "$EVIDENCE_DIR"
SERIAL="$("$ADB_BIN" devices | awk '/^emulator-[0-9]+[[:space:]]+device$/{print $1; exit}')"

STARTED_EMULATOR=0
if [ -z "$SERIAL" ]; then
  if [ ! -x "$EMULATOR_BIN" ]; then
    echo "ERROR: No online Android emulator and emulator binary missing at $EMULATOR_BIN" >&2
    exit 2
  fi
  "$EMULATOR_BIN" -avd "$AVD_NAME" -no-snapshot-save -no-audio -no-boot-anim -gpu swiftshader_indirect >"$EVIDENCE_DIR/emulator-boot.log" 2>&1 &
  STARTED_EMULATOR=1
  "$ADB_BIN" wait-for-device
  for _ in $(seq 1 90); do
    if [ "$("$ADB_BIN" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" = "1" ]; then
      break
    fi
    sleep 2
  done
  SERIAL="$("$ADB_BIN" devices | awk '/^emulator-[0-9]+[[:space:]]+device$/{print $1; exit}')"
fi

if [ -z "$SERIAL" ]; then
  echo "ERROR: Android emulator failed to come online." >&2
  exit 2
fi

echo "Android smoke target: serial=$SERIAL avd=$AVD_NAME apk=$APK_PATH evidence=$EVIDENCE_DIR"

# Non-destructive in-place update/install only (never uninstall or pm clear).
"$ADB_BIN" -s "$SERIAL" install -r "$APK_PATH"
"$ADB_BIN" -s "$SERIAL" logcat -c || true

LAUNCH_COMPONENT="$("$ADB_BIN" -s "$SERIAL" shell cmd package resolve-activity --brief -c android.intent.category.LAUNCHER "$PACKAGE_ID" | tr -d '\r' | tail -n 1)"
if [ -z "$LAUNCH_COMPONENT" ] || [[ "$LAUNCH_COMPONENT" == *"No activity found"* ]]; then
  echo "ERROR: Could not resolve launcher activity for $PACKAGE_ID: $LAUNCH_COMPONENT" >&2
  exit 2
fi

"$ADB_BIN" -s "$SERIAL" shell am start -W -n "$LAUNCH_COMPONENT" | tee "$EVIDENCE_DIR/launch.txt"
sleep 6

PID="$("$ADB_BIN" -s "$SERIAL" shell pidof "$PACKAGE_ID" | tr -d '\r' || true)"
test -n "$PID"

"$ADB_BIN" -s "$SERIAL" exec-out screencap -p >"$EVIDENCE_DIR/android-emulator-launch.png"
"$ADB_BIN" -s "$SERIAL" logcat -d --pid="$PID" >"$EVIDENCE_DIR/android-logcat.txt" || "$ADB_BIN" -s "$SERIAL" logcat -d -t 300 >"$EVIDENCE_DIR/android-logcat.txt"
"$ADB_BIN" -s "$SERIAL" shell am force-stop "$PACKAGE_ID" || true

if [ "$STARTED_EMULATOR" -eq 1 ]; then
  "$ADB_BIN" -s "$SERIAL" emu kill >/dev/null 2>&1 || true
fi

test -s "$EVIDENCE_DIR/android-emulator-launch.png"
echo "ANDROID_EMULATOR_SMOKE_PASS serial=$SERIAL pid=$PID screenshot=$EVIDENCE_DIR/android-emulator-launch.png"
