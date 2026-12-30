#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app_path="${1:-$root/artifacts/alpha/osx-arm64/Tapal.app}"
if [[ "$app_path" != /* ]]; then
  app_path="$root/$app_path"
fi

keep_app="${TAPAL_STATE_VISUAL_SMOKE_KEEP_APP:-0}"
smoke_tmp_root="${TAPAL_STATE_VISUAL_SMOKE_TMPDIR:-/private/tmp}"
home_dir="$(mktemp -d "$smoke_tmp_root/tapal-macos-state-visual-smoke.XXXXXX")"
capture_dir="${TAPAL_STATE_VISUAL_SMOKE_OUTPUT_DIR:-$home_dir/visual}"
window_size="${TAPAL_STATE_VISUAL_SMOKE_SIZE:-1440x900}"
theme_mode="${TAPAL_STATE_VISUAL_SMOKE_THEME_MODE:-Light}"
density="${TAPAL_STATE_VISUAL_SMOKE_DENSITY:-Comfortable}"
reduced_motion="${TAPAL_STATE_VISUAL_SMOKE_REDUCED_MOTION:-system}"
high_contrast="${TAPAL_STATE_VISUAL_SMOKE_HIGH_CONTRAST:-0}"
state_scope="${TAPAL_STATE_VISUAL_SMOKE_SCOPE:-full}"
variant_label="${TAPAL_STATE_VISUAL_SMOKE_VARIANT:-}"
startup_log="$home_dir/logs/startup.log"
pid=""
previous_tapal_home="$(launchctl getenv TAPAL_HOME 2>/dev/null || true)"
previous_smoke_seed_mailbox="$(launchctl getenv TAPAL_SMOKE_SEED_MAILBOX 2>/dev/null || true)"
previous_smoke_window_size="$(launchctl getenv TAPAL_SMOKE_WINDOW_SIZE 2>/dev/null || true)"

cleanup() {
  if [[ "$keep_app" != "1" && -n "$pid" ]]; then
    kill "$pid" >/dev/null 2>&1 || true
  fi
  if [[ -n "$previous_tapal_home" ]]; then
    launchctl setenv TAPAL_HOME "$previous_tapal_home" >/dev/null 2>&1 || true
  else
    launchctl unsetenv TAPAL_HOME >/dev/null 2>&1 || true
  fi
  if [[ -n "$previous_smoke_seed_mailbox" ]]; then
    launchctl setenv TAPAL_SMOKE_SEED_MAILBOX "$previous_smoke_seed_mailbox" >/dev/null 2>&1 || true
  else
    launchctl unsetenv TAPAL_SMOKE_SEED_MAILBOX >/dev/null 2>&1 || true
  fi
  if [[ -n "$previous_smoke_window_size" ]]; then
    launchctl setenv TAPAL_SMOKE_WINDOW_SIZE "$previous_smoke_window_size" >/dev/null 2>&1 || true
  else
    launchctl unsetenv TAPAL_SMOKE_WINDOW_SIZE >/dev/null 2>&1 || true
  fi
  if [[ "$keep_app" != "1" ]]; then
    rm -rf "$home_dir"
  else
    echo "State visual smoke TAPAL_HOME kept at: $home_dir"
  fi
}
trap cleanup EXIT

if [[ ! -d "$app_path" ]]; then
  echo "Tapal.app not found: $app_path" >&2
  exit 2
fi

if [[ ! "$window_size" =~ ^[0-9]+x[0-9]+$ ]]; then
  echo "Invalid TAPAL_STATE_VISUAL_SMOKE_SIZE '$window_size'. Use WIDTHxHEIGHT." >&2
  exit 2
fi

case "$theme_mode" in
  Light|Dark|System) ;;
  *)
    echo "Invalid TAPAL_STATE_VISUAL_SMOKE_THEME_MODE '$theme_mode'. Use Light, Dark, or System." >&2
    exit 2
    ;;
esac

case "$density" in
  Comfortable|Compact|"High Density") ;;
  *)
    echo "Invalid TAPAL_STATE_VISUAL_SMOKE_DENSITY '$density'. Use Comfortable, Compact, or High Density." >&2
    exit 2
    ;;
esac

case "$reduced_motion" in
  system|0|1) ;;
  *)
    echo "Invalid TAPAL_STATE_VISUAL_SMOKE_REDUCED_MOTION '$reduced_motion'. Use system, 0, or 1." >&2
    exit 2
    ;;
esac

case "$high_contrast" in
  0|1) ;;
  *)
    echo "Invalid TAPAL_STATE_VISUAL_SMOKE_HIGH_CONTRAST '$high_contrast'. Use 0 or 1." >&2
    exit 2
    ;;
esac

case "$state_scope" in
  full|card-core|card-home) ;;
  *)
    echo "Invalid TAPAL_STATE_VISUAL_SMOKE_SCOPE '$state_scope'. Use full, card-core, or card-home." >&2
    exit 2
    ;;
esac

if [[ -n "$variant_label" && ! "$variant_label" =~ ^[A-Za-z0-9._-]+$ ]]; then
  echo "Invalid TAPAL_STATE_VISUAL_SMOKE_VARIANT '$variant_label'. Use letters, numbers, dots, underscores, or hyphens." >&2
  exit 2
fi

mkdir -p "$capture_dir"
mkdir -p "$home_dir/config"

reduced_motion_json="null"
if [[ "$reduced_motion" == "0" ]]; then
  reduced_motion_json="false"
elif [[ "$reduced_motion" == "1" ]]; then
  reduced_motion_json="true"
fi

high_contrast_json="false"
if [[ "$high_contrast" == "1" ]]; then
  high_contrast_json="true"
fi

printf '{\n  "schemaVersion": 2,\n  "themeMode": "%s",\n  "density": "%s",\n  "reducedMotionOverride": %s,\n  "highContrastEnabled": %s\n}\n' \
  "$theme_mode" \
  "$density" \
  "$reduced_motion_json" \
  "$high_contrast_json" \
  > "$home_dir/config/appearance-preferences.json"

echo "Appearance profile: variant=${variant_label:-default} theme=$theme_mode density=$density reduced-motion=$reduced_motion high-contrast=$high_contrast scope=$state_scope"

launch_tapal() {
  local seed_mailbox="$1"
  local label="$2"

  if [[ -n "$pid" ]]; then
    kill "$pid" >/dev/null 2>&1 || true
    pid=""
  fi

  rm -f "$startup_log"
  launchctl setenv TAPAL_HOME "$home_dir"
  launchctl setenv TAPAL_SMOKE_WINDOW_SIZE "$window_size"
  if [[ "$seed_mailbox" == "1" ]]; then
    launchctl setenv TAPAL_SMOKE_SEED_MAILBOX "1"
  else
    launchctl unsetenv TAPAL_SMOKE_SEED_MAILBOX >/dev/null 2>&1 || true
  fi

  open -n "$app_path"

  local deadline=$((SECONDS + 20))
  while [[ ! -f "$startup_log" && "$SECONDS" -lt "$deadline" ]]; do
    sleep 0.25
  done

  if [[ ! -f "$startup_log" ]]; then
    echo "Startup log was not created at $startup_log for $label. Built-in pre-bootstrap startup.log writes remain disabled until TAPAL_STARTUP_TRACE=1 is paired with an admitted private DiagnosticSink writer." >&2
    exit 2
  fi

  pid="$(sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' "$startup_log" | head -1)"
  if [[ -z "$pid" ]]; then
    echo "Could not read Tapal pid from $startup_log for $label" >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  deadline=$((SECONDS + 30))
  while ! grep -q "MainWindow.Opened: completed." "$startup_log" && [[ "$SECONDS" -lt "$deadline" ]]; do
    if ! ps -p "$pid" >/dev/null 2>&1; then
      echo "Tapal exited before main window opened for $label." >&2
      sed -n '1,220p' "$startup_log" >&2
      exit 1
    fi
    sleep 0.5
  done

  if ! grep -q "MainWindow.Opened: completed." "$startup_log"; then
    echo "Tapal did not complete main window startup for $label." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  if [[ "$seed_mailbox" == "1" ]] && ! grep -q "Smoke mailbox seed: completed." "$startup_log"; then
    echo "Tapal did not seed the smoke mailbox for $label." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  if ! grep -q "Render timer fallback: disabled." "$startup_log"; then
    echo "Tapal did not use the normal native render path for $label." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  if ! grep -q "MainWindow: smoke window size override applied" "$startup_log"; then
    echo "Tapal did not apply the state visual smoke window size for $label." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi
}

press_accessibility_title() {
  local title="$1"
  local expected_log="${2:-}"
  local line_start
  line_start="$(wc -l < "$startup_log" | tr -d ' ')"
  line_start=$((line_start + 1))

  /usr/bin/osascript -e 'on run argv
    set targetPid to item 1 of argv as integer
    tell application "System Events"
      set frontmost of (first process whose unix id is targetPid) to true
    end tell
  end run' "$pid" >/dev/null 2>&1 || true

  local deadline=$((SECONDS + 12))
  local pressed=0
  while [[ "$SECONDS" -lt "$deadline" ]]; do
    if swift - "$pid" "$title" <<'SWIFT'
import ApplicationServices
import Foundation

let pid = Int32(CommandLine.arguments[1])!
let targetTitle = CommandLine.arguments[2]

func attribute(_ element: AXUIElement, _ name: String) -> CFTypeRef? {
    var value: CFTypeRef?
    let result = AXUIElementCopyAttributeValue(element, name as CFString, &value)
    return result.rawValue == 0 ? value : nil
}

func stringAttribute(_ element: AXUIElement, _ name: String) -> String? {
    attribute(element, name) as? String
}

let app = AXUIElementCreateApplication(pid)
var queue: [AXUIElement] = [app]
if let windows = attribute(app, kAXWindowsAttribute) as? [AXUIElement] {
    queue.append(contentsOf: windows)
}

var visited = 0
while !queue.isEmpty && visited < 5000 {
    visited += 1
    let element = queue.removeFirst()
    let title = stringAttribute(element, kAXTitleAttribute)
        ?? stringAttribute(element, kAXDescriptionAttribute)
        ?? stringAttribute(element, kAXValueAttribute)

    if title == targetTitle {
        let result = AXUIElementPerformAction(element, kAXPressAction as CFString)
        if result.rawValue == 0 {
            print("Pressed accessibility title: \(targetTitle)")
            exit(0)
        }

        fputs("Found accessibility title '\(targetTitle)' but AXPress failed with \(result.rawValue).\n", stderr)
        exit(3)
    }

    if let children = attribute(element, kAXChildrenAttribute) as? [AXUIElement] {
        queue.append(contentsOf: children)
    }
    if let visibleChildren = attribute(element, "AXVisibleChildren") as? [AXUIElement] {
        queue.append(contentsOf: visibleChildren)
    }
}

fputs("Accessibility title '\(targetTitle)' was not found.\n", stderr)
exit(2)
SWIFT
    then
      pressed=1
      break
    fi
    sleep 0.4
  done

  if [[ "$pressed" != "1" ]]; then
    echo "Could not press accessibility title '$title'." >&2
    exit 1
  fi

  if [[ -z "$expected_log" ]]; then
    sleep 0.8
    return
  fi

  deadline=$((SECONDS + 12))
  while [[ "$SECONDS" -lt "$deadline" ]]; do
    if tail -n +"$line_start" "$startup_log" | grep -Eq "$expected_log"; then
      sleep 0.8
      return
    fi
    sleep 0.25
  done

  echo "Timed out waiting for log pattern '$expected_log' after pressing '$title'." >&2
  tail -n +"$line_start" "$startup_log" >&2
  exit 1
}

wait_accessibility_title() {
  local title="$1"
  local required="${2:-1}"
  local timeout_seconds="${3:-12}"
  local deadline=$((SECONDS + timeout_seconds))

  while [[ "$SECONDS" -lt "$deadline" ]]; do
    if swift - "$pid" "$title" <<'SWIFT' >/dev/null 2>&1
import ApplicationServices
import Foundation

let pid = Int32(CommandLine.arguments[1])!
let targetTitle = CommandLine.arguments[2]

func attribute(_ element: AXUIElement, _ name: String) -> CFTypeRef? {
    var value: CFTypeRef?
    let result = AXUIElementCopyAttributeValue(element, name as CFString, &value)
    return result.rawValue == 0 ? value : nil
}

func stringAttribute(_ element: AXUIElement, _ name: String) -> String? {
    attribute(element, name) as? String
}

let app = AXUIElementCreateApplication(pid)
var queue: [AXUIElement] = [app]
if let windows = attribute(app, kAXWindowsAttribute) as? [AXUIElement] {
    queue.append(contentsOf: windows)
}

var visited = 0
while !queue.isEmpty && visited < 5000 {
    visited += 1
    let element = queue.removeFirst()
    let title = stringAttribute(element, kAXTitleAttribute)
        ?? stringAttribute(element, kAXDescriptionAttribute)
        ?? stringAttribute(element, kAXValueAttribute)

    if title == targetTitle {
        exit(0)
    }

    if let children = attribute(element, kAXChildrenAttribute) as? [AXUIElement] {
        queue.append(contentsOf: children)
    }
    if let visibleChildren = attribute(element, "AXVisibleChildren") as? [AXUIElement] {
        queue.append(contentsOf: visibleChildren)
    }
}

exit(2)
SWIFT
    then
      echo "Saw accessibility title: $title"
      sleep 0.5
      return
    fi
    sleep 0.25
  done

  if [[ "$required" == "0" ]]; then
    return 1
  fi

  echo "Timed out waiting for accessibility title '$title'." >&2
  exit 1
}

capture_window() {
  local state="$1"
  local state_safe
  state_safe="$(printf '%s' "$state" | tr -c 'A-Za-z0-9._-' '_')"
  local file_prefix=""
  if [[ -n "$variant_label" ]]; then
    file_prefix="$variant_label-"
  fi
  local capture_path="$capture_dir/tapal-state-$file_prefix$state_safe.png"

  local window_info
  window_info="$(swift - "$pid" "$state" <<'SWIFT'
import CoreGraphics
import Foundation

let pid = Int32(CommandLine.arguments[1])!
let state = CommandLine.arguments[2]

let windows = (CGWindowListCopyWindowInfo(CGWindowListOption(arrayLiteral: .optionAll), kCGNullWindowID) as? [[String: Any]] ?? [])
    .filter {
        ($0[kCGWindowOwnerPID as String] as? Int32) == pid &&
        ($0[kCGWindowLayer as String] as? Int) == 0
    }
    .sorted {
        let left = ($0[kCGWindowBounds as String] as? [String: CGFloat]) ?? [:]
        let right = ($1[kCGWindowBounds as String] as? [String: CGFloat]) ?? [:]
        return (left["Width"] ?? 0) * (left["Height"] ?? 0) > (right["Width"] ?? 0) * (right["Height"] ?? 0)
    }

guard let window = windows.first,
      let windowNumber = window[kCGWindowNumber as String] as? UInt32,
      let bounds = window[kCGWindowBounds as String] as? [String: CGFloat] else {
    fputs("CoreGraphics did not expose an onscreen Tapal window for state \(state).\n", stderr)
    exit(1)
}

let title = window[kCGWindowName as String] ?? "untitled"
print("\(windowNumber)\tstate=\(state)\ttitle=\(title)\tbounds=\(bounds)")
SWIFT
  )"

  local window_id="${window_info%%$'\t'*}"
  local window_detail="${window_info#*$'\t'}"
  echo "CoreGraphics window: $window_detail"

  /usr/bin/osascript -e 'on run argv
    set targetPid to item 1 of argv as integer
    tell application "System Events"
      set frontmost of (first process whose unix id is targetPid) to true
    end tell
  end run' "$pid" >/dev/null 2>&1 || true
  sleep 0.2

  if ! screencapture -x -l "$window_id" "$capture_path"; then
    echo "macOS refused Tapal window capture for window id $window_id." >&2
    echo "Grant Screen Recording permission to the runner or use an approved ScreenCaptureKit-based harness." >&2
    exit 1
  fi

  if [[ ! -s "$capture_path" ]]; then
    echo "Tapal state capture was not written at $capture_path" >&2
    exit 1
  fi

  swift - "$capture_path" "$state" <<'SWIFT'
import CoreGraphics
import Foundation
import ImageIO

let outputPath = CommandLine.arguments[1]
let state = CommandLine.arguments[2]
let outputURL = URL(fileURLWithPath: outputPath)
guard let imageSource = CGImageSourceCreateWithURL(outputURL as CFURL, nil),
      let image = CGImageSourceCreateImageAtIndex(imageSource, 0, nil) else {
    fputs("Could not read Tapal state PNG for \(state) at \(outputPath).\n", stderr)
    exit(1)
}

let width = image.width
let height = image.height
let pixelCount = width * height
let bytesPerPixel = 4
let bytesPerRow = width * bytesPerPixel
var pixels = [UInt8](repeating: 0, count: pixelCount * bytesPerPixel)
let colorSpace = CGColorSpaceCreateDeviceRGB()
let rendered = pixels.withUnsafeMutableBytes { buffer -> Bool in
    guard let context = CGContext(
        data: buffer.baseAddress,
        width: width,
        height: height,
        bitsPerComponent: 8,
        bytesPerRow: bytesPerRow,
        space: colorSpace,
        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else {
        return false
    }

    context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
    return true
}

guard rendered else {
    fputs("Could not render Tapal state pixels for \(state) analysis.\n", stderr)
    exit(1)
}

let stride = max(1, pixelCount / 20_000)
var sampleCount = 0
var brightCount = 0
var lumaTotal = 0
var buckets = Set<Int>()

var pixelIndex = 0
while pixelIndex < pixelCount {
    let offset = pixelIndex * bytesPerPixel
    let red = Int(pixels[offset])
    let green = Int(pixels[offset + 1])
    let blue = Int(pixels[offset + 2])
    let alpha = Int(pixels[offset + 3])
    if alpha > 0 {
        let luma = (red * 299 + green * 587 + blue * 114) / 1000
        lumaTotal += luma
        if luma > 15 {
            brightCount += 1
        }

        buckets.insert(((red / 32) << 10) | ((green / 32) << 5) | (blue / 32))
        sampleCount += 1
    }

    pixelIndex += stride
}

guard sampleCount > 100 else {
    fputs("Tapal state capture for \(state) had too few visible pixels.\n", stderr)
    exit(1)
}

let meanLuma = Double(lumaTotal) / Double(sampleCount)
let brightRatio = Double(brightCount) / Double(sampleCount)
let distinctBuckets = buckets.count

print("Captured Tapal state PNG [\(state)]: \(outputPath)")
print(String(format: "Pixel stats [%@]: %dx%d samples=%d meanLuma=%.2f brightRatio=%.3f colorBuckets=%d", state, width, height, sampleCount, meanLuma, brightRatio, distinctBuckets))

if meanLuma < 4 || brightRatio < 0.01 || distinctBuckets < 4 {
    fputs("Tapal state capture for \(state) appears blank or visually degenerate.\n", stderr)
    exit(1)
}
SWIFT
}

captured_states=()
capture_state() {
  local state="$1"
  capture_window "$state"
  captured_states+=("$state")
}

capture_contains_text() {
  local state="$1"
  local expected_text="$2"
  local state_safe
  state_safe="$(printf '%s' "$state" | tr -c 'A-Za-z0-9._-' '_')"
  local file_prefix=""
  if [[ -n "$variant_label" ]]; then
    file_prefix="$variant_label-"
  fi
  local capture_path="$capture_dir/tapal-state-$file_prefix$state_safe.png"

  swift - "$capture_path" "$state" "$expected_text" <<'SWIFT'
import CoreGraphics
import Foundation
import ImageIO
import Vision

let capturePath = CommandLine.arguments[1]
let state = CommandLine.arguments[2]
let expectedText = CommandLine.arguments[3].lowercased()
let captureURL = URL(fileURLWithPath: capturePath)

guard let imageSource = CGImageSourceCreateWithURL(captureURL as CFURL, nil),
      let image = CGImageSourceCreateImageAtIndex(imageSource, 0, nil) else {
    fputs("Could not read Tapal state PNG for text readiness at \(capturePath).\n", stderr)
    exit(1)
}

let request = VNRecognizeTextRequest()
request.recognitionLevel = .fast
request.usesLanguageCorrection = false

do {
    try VNImageRequestHandler(cgImage: image, options: [:]).perform([request])
} catch {
    fputs("Could not recognize text for Tapal state \(state): \(error.localizedDescription)\n", stderr)
    exit(1)
}

let recognizedText = (request.results ?? [])
    .compactMap { $0.topCandidates(1).first?.string }
    .joined(separator: " ")
    .lowercased()

guard recognizedText.contains(expectedText) else {
    fputs("Tapal state \(state) is not text-ready; expected '\(expectedText)'.\n", stderr)
    exit(1)
}

print("Text readiness [\(state)]: found '\(expectedText)'.")
SWIFT
}

capture_state_when_text_ready() {
  local state="$1"
  local expected_text="$2"
  local deadline=$((SECONDS + 10))

  while [[ "$SECONDS" -lt "$deadline" ]]; do
    capture_window "$state"
    if capture_contains_text "$state" "$expected_text"; then
      captured_states+=("$state")
      return
    fi
    sleep 0.5
  done

  echo "Tapal state '$state' did not paint expected text '$expected_text' before capture." >&2
  exit 1
}

scroll_window_down() {
  local pixels="${1:-650}"

  /usr/bin/osascript -e 'on run argv
    set targetPid to item 1 of argv as integer
    tell application "System Events"
      set frontmost of (first process whose unix id is targetPid) to true
    end tell
  end run' "$pid" >/dev/null 2>&1 || true

  swift - "$pid" "$pixels" <<'SWIFT'
import CoreGraphics
import Foundation

let pid = Int32(CommandLine.arguments[1])!
let pixels = Int32(CommandLine.arguments[2]) ?? 650
let windows = (CGWindowListCopyWindowInfo(CGWindowListOption(arrayLiteral: .optionAll), kCGNullWindowID) as? [[String: Any]] ?? [])
    .filter {
        ($0[kCGWindowOwnerPID as String] as? Int32) == pid &&
        ($0[kCGWindowLayer as String] as? Int) == 0
    }
    .sorted {
        let left = ($0[kCGWindowBounds as String] as? [String: CGFloat]) ?? [:]
        let right = ($1[kCGWindowBounds as String] as? [String: CGFloat]) ?? [:]
        return (left["Width"] ?? 0) * (left["Height"] ?? 0) > (right["Width"] ?? 0) * (right["Height"] ?? 0)
    }

guard let window = windows.first,
      let bounds = window[kCGWindowBounds as String] as? [String: CGFloat] else {
    fputs("Could not find Tapal window bounds before scrolling.\n", stderr)
    exit(1)
}

let point = CGPoint(
    x: (bounds["X"] ?? 0) + (bounds["Width"] ?? 0) * 0.55,
    y: (bounds["Y"] ?? 0) + (bounds["Height"] ?? 0) * 0.66)
CGWarpMouseCursorPosition(point)
usleep(120_000)

for _ in 0..<4 {
    guard let event = CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 1, wheel1: -pixels, wheel2: 0, wheel3: 0) else {
        fputs("Could not create scroll-wheel event.\n", stderr)
        exit(1)
    }

    event.post(tap: .cghidEventTap)
    usleep(120_000)
}
SWIFT
  sleep 0.9
}

scroll_window_up() {
  local pixels="${1:-650}"
  scroll_window_down "-$pixels"
}

press_escape_key() {
  /usr/bin/osascript -e 'on run argv
    set targetPid to item 1 of argv as integer
    tell application "System Events"
      set targetProcess to first process whose unix id is targetPid
      set frontmost of targetProcess to true
      key code 53
    end tell
  end run' "$pid" >/dev/null
  sleep 0.4
}

launch_tapal 0 "first-run states"
capture_state "welcome"
if wait_accessibility_title "Get Started" 0 4; then
  press_accessibility_title "Get Started" "Native accessibility action handled: get-started\\."
else
  wait_accessibility_title "Skip setup for now"
fi
capture_state "account-setup"
press_accessibility_title "Skip setup for now" "Native accessibility action handled: setup-skip-all\\."
capture_state_when_text_ready "no-account-home" "clear years"
if [[ "$state_scope" == "card-home" ]]; then
  echo "Tapal packaged macOS state visual smoke passed for $app_path variant=${variant_label:-default} theme=$theme_mode density=$density reduced-motion=$reduced_motion high-contrast=$high_contrast scope=$state_scope states=${captured_states[*]}"
  exit 0
fi
if [[ "$state_scope" == "full" ]]; then
  press_accessibility_title "Open Cleaning Assistant" "Native accessibility action handled: rail-open-cleaning\\."
  capture_state "cleaning-assistant-empty"
  press_accessibility_title "Open Settings" "Native accessibility action handled: rail-open-settings\\."
  capture_state "settings"
  press_accessibility_title "Open Viewing settings"
  capture_state "settings-viewing"
  scroll_window_down 520
  capture_state "settings-viewing-signals"
  scroll_window_up 520
  press_accessibility_title "Open Mail settings"
  capture_state "settings-mail"
  scroll_window_down 520
  capture_state "settings-mail-labels"
  scroll_window_up 520
  press_accessibility_title "Open Writing settings"
  capture_state "settings-writing"
  scroll_window_down 520
  capture_state "settings-writing-vacation"
  scroll_window_up 520
  press_accessibility_title "Open Rules settings"
  capture_state "settings-rules"
  scroll_window_down 520
  capture_state "settings-rules-preview"
  scroll_window_up 520
  press_accessibility_title "Open Safety settings"
  capture_state "settings-safety"
  press_accessibility_title "Open Cleanup settings"
  capture_state "settings-cleanup"
  press_accessibility_title "Open Privacy settings"
  capture_state "settings-privacy"
  press_accessibility_title "Open Helpers settings"
  capture_state "settings-helpers"
  press_accessibility_title "Open Support settings"
  capture_state "settings-support"
  scroll_window_down 560
  capture_state "settings-support-import-mail"
  press_accessibility_title "Open About Tapal settings"
  scroll_window_up 560
  capture_state "settings-about"
else
  press_accessibility_title "Open Settings" "Native accessibility action handled: rail-open-settings\\."
  capture_state "settings"
  press_accessibility_title "Open Writing settings"
  capture_state "settings-writing"
fi

launch_tapal 1 "seeded mailbox states"
press_accessibility_title "Open Mail workspace" "Native accessibility action handled: rail-open-mail\\."
capture_state "seeded-mailbox"
press_accessibility_title "Collapse Account Rail" "Native accessibility action handled: pane-collapse-accounts\\."
wait_accessibility_title "Expand Account Rail"
capture_state "seeded-accounts-collapsed"
press_accessibility_title "Expand Account Rail" "Native accessibility action handled: pane-expand-accounts\\."
wait_accessibility_title "Collapse Account Rail"
if [[ "$state_scope" == "full" ]]; then
  capture_state "seeded-accounts-restored"
fi
press_accessibility_title "Collapse Conversation List" "Native accessibility action handled: pane-collapse-message-list\\."
wait_accessibility_title "Expand Conversation List"
capture_state "seeded-message-list-collapsed"
press_accessibility_title "Expand Conversation List" "Native accessibility action handled: pane-expand-message-list\\."
wait_accessibility_title "Collapse Conversation List"
if [[ "$state_scope" == "full" ]]; then
  capture_state "seeded-message-list-restored"
  press_accessibility_title "Collapse Content Workspace" "Native accessibility action handled: pane-collapse-content\\."
  wait_accessibility_title "Expand Content Workspace"
  capture_state "seeded-content-workspace-collapsed"
  press_accessibility_title "Expand Content Workspace" "Native accessibility action handled: pane-expand-content\\."
  wait_accessibility_title "Collapse Content Workspace"
  press_accessibility_title "Collapse Status Bar" "Native accessibility action handled: pane-collapse-status\\."
  wait_accessibility_title "Expand Status Bar"
  capture_state "seeded-status-bar-collapsed"
  press_accessibility_title "Expand Status Bar" "Native accessibility action handled: pane-expand-status\\."
  wait_accessibility_title "Collapse Status Bar"
fi
press_accessibility_title "Collapse Context Rail" "Native accessibility action handled: rail-collapse-menu\\."
wait_accessibility_title "Expand Context Rail"
capture_state "seeded-app-menu-collapsed"
press_accessibility_title "Expand Context Rail" "Native accessibility action handled: rail-expand-menu\\."
wait_accessibility_title "Collapse Context Rail"
if [[ "$state_scope" == "full" ]]; then
  capture_state "seeded-app-menu-restored"
  press_accessibility_title "Open Calendar panel" "Native accessibility action handled: rail-open-calendar\\."
  capture_state "seeded-calendar-panel"
  press_accessibility_title "Open Contacts panel" "Native accessibility action handled: rail-open-contacts\\."
  capture_state "seeded-contacts-panel"
  press_accessibility_title "Open Tasks panel" "Native accessibility action handled: rail-open-tasks\\."
  capture_state "seeded-tasks-panel"
  press_accessibility_title "Open Files panel" "Native accessibility action handled: rail-open-files\\."
  capture_state "seeded-files-panel"
  press_accessibility_title "Open Assistant panel" "Native accessibility action handled: rail-open-ai\\."
  capture_state "seeded-assistant-panel"
  press_accessibility_title "Open Mail Setup" "Native accessibility action handled: rail-open-providers\\."
  capture_state "seeded-mail-setup"
  press_accessibility_title "Open Activity" "Native accessibility action handled: rail-open-audit\\."
  capture_state "seeded-activity"
  press_accessibility_title "Open Commands" "Native accessibility action handled: rail-open-command\\."
  capture_state "seeded-commands"
  press_escape_key
  press_accessibility_title "Keyboard shortcuts" "Native accessibility action handled: rail-open-shortcuts\\."
  capture_state "seeded-shortcuts"
  press_escape_key
  press_accessibility_title "Open Mail workspace" "Native accessibility action handled: rail-open-mail\\."
  press_accessibility_title "New message" "Native accessibility action handled: compose-new-message\\."
  capture_state "composer"
  press_accessibility_title "Close composer" "Native accessibility action handled: composer-close\\."
fi
press_accessibility_title "Open Cleaning Assistant" "Native accessibility action handled: rail-open-cleaning\\."
capture_state "seeded-cleaning-assistant"

echo "Tapal packaged macOS state visual smoke passed for $app_path variant=${variant_label:-default} theme=$theme_mode density=$density reduced-motion=$reduced_motion high-contrast=$high_contrast scope=$state_scope states=${captured_states[*]}"
