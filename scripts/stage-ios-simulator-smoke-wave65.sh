#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal contributors.
# Staged non-destructive iOS Simulator smoke runner for Wave 65 (Coordinator-executed).
set -euo pipefail

APP_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
BUNDLE_ID="com.tapal.app"
EVIDENCE_DIR="${TAPAL_IOS_SMOKE_EVIDENCE_DIR:-$APP_ROOT/artifacts/wave65-mobile-smoke/ios}"
APP_BUNDLE="${1:-${TAPAL_IOS_APP_PATH:-}}"
DEVICE_UDID="${TAPAL_IOS_SIM_UDID:-}"

if [ -z "$APP_BUNDLE" ]; then
  APP_BUNDLE="$(find "$APP_ROOT/src/Tapal.Platform.iOS/bin" -type d -name "*.app" 2>/dev/null | head -n 1 || true)"
fi

if [ -z "$APP_BUNDLE" ] || [ ! -d "$APP_BUNDLE" ]; then
  echo "ERROR: iOS simulator .app bundle not found. Pass path as \$1 or build iossimulator-arm64 first." >&2
  exit 2
fi

if [ -z "$DEVICE_UDID" ]; then
  DEVICE_UDID="$(xcrun simctl list devices available -j | python3 -c '
import json, sys
data = json.load(sys.stdin)
booted = []
available = []
for rt, devs in data.get("devices", {}).items():
    if "iOS" not in rt:
        continue
    for d in devs:
        if not d.get("isAvailable"):
            continue
        if d.get("state") == "Booted":
            booted.append((rt, d["name"], d["udid"]))
        else:
            available.append((rt, d["name"], d["udid"]))
if booted:
    print(booted[0][2])
elif available:
    iphones = [x for x in available if "iPhone" in x[1]]
    print((iphones[-1] if iphones else available[-1])[2])
' || true)"
fi

if [ -z "$DEVICE_UDID" ]; then
  echo "ERROR: No available iOS simulator device found." >&2
  exit 2
fi

mkdir -p "$EVIDENCE_DIR"
echo "iOS smoke target: udid=$DEVICE_UDID bundle=$APP_BUNDLE evidence=$EVIDENCE_DIR"

xcrun simctl boot "$DEVICE_UDID" >/dev/null 2>&1 || true
xcrun simctl bootstatus "$DEVICE_UDID" -b

# Non-destructive in-place update/install only (never uninstall/erase).
xcrun simctl terminate "$DEVICE_UDID" "$BUNDLE_ID" >/dev/null 2>&1 || true
xcrun simctl install "$DEVICE_UDID" "$APP_BUNDLE"

xcrun simctl launch "$DEVICE_UDID" "$BUNDLE_ID" | tee "$EVIDENCE_DIR/launch.txt"
sleep 6

xcrun simctl io "$DEVICE_UDID" screenshot "$EVIDENCE_DIR/ios-simulator-launch.png"
xcrun simctl spawn "$DEVICE_UDID" log show --last 2m --predicate 'processImagePath CONTAINS "Tapal"' >"$EVIDENCE_DIR/ios-syslog.txt" 2>&1 || true
xcrun simctl terminate "$DEVICE_UDID" "$BUNDLE_ID" >/dev/null 2>&1 || true

test -s "$EVIDENCE_DIR/ios-simulator-launch.png"
echo "IOS_SIMULATOR_SMOKE_PASS udid=$DEVICE_UDID screenshot=$EVIDENCE_DIR/ios-simulator-launch.png"
