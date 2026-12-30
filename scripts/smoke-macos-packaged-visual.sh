#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app_path="${1:-$root/artifacts/alpha/osx-arm64/Tapal.app}"
if [[ "$app_path" != /* ]]; then
  app_path="$root/$app_path"
fi

keep_app="${TAPAL_VISUAL_SMOKE_KEEP_APP:-0}"
seed_mailbox="${TAPAL_SMOKE_SEED_MAILBOX:-0}"
smoke_tmp_root="${TAPAL_VISUAL_SMOKE_TMPDIR:-/private/tmp}"
home_dir="$(mktemp -d "$smoke_tmp_root/tapal-macos-visual-smoke.XXXXXX")"
capture_dir="${TAPAL_VISUAL_SMOKE_OUTPUT_DIR:-$home_dir/visual}"
visual_sizes="${TAPAL_VISUAL_SMOKE_SIZES:-minimum:1180x760,laptop:1366x768,desktop:1440x900,ultrawide:1800x980}"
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
    echo "Visual smoke TAPAL_HOME kept at: $home_dir"
  fi
}
trap cleanup EXIT

if [[ ! -d "$app_path" ]]; then
  echo "Tapal.app not found: $app_path" >&2
  exit 2
fi

mkdir -p "$capture_dir"

launch_tapal_for_profile() {
  local profile="$1"
  local width="$2"
  local height="$3"

  if [[ -n "$pid" ]]; then
    kill "$pid" >/dev/null 2>&1 || true
    pid=""
  fi

  rm -f "$startup_log"
  launchctl setenv TAPAL_HOME "$home_dir"
  launchctl setenv TAPAL_SMOKE_WINDOW_SIZE "${width}x${height}"
  if [[ "$seed_mailbox" == "1" ]]; then
    launchctl setenv TAPAL_SMOKE_SEED_MAILBOX "1"
  else
    launchctl unsetenv TAPAL_SMOKE_SEED_MAILBOX >/dev/null 2>&1 || true
  fi
  open -n "$app_path"

  deadline=$((SECONDS + 20))
  while [[ ! -f "$startup_log" && "$SECONDS" -lt "$deadline" ]]; do
    sleep 0.25
  done

  if [[ ! -f "$startup_log" ]]; then
    echo "Startup log was not created at $startup_log for profile $profile. Built-in pre-bootstrap startup.log writes remain disabled until TAPAL_STARTUP_TRACE=1 is paired with an admitted private DiagnosticSink writer." >&2
    exit 2
  fi

  pid="$(sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' "$startup_log" | head -1)"
  if [[ -z "$pid" ]]; then
    echo "Could not read Tapal pid from $startup_log for profile $profile" >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  deadline=$((SECONDS + 30))
  while ! grep -q "MainWindow.Opened: completed." "$startup_log" && [[ "$SECONDS" -lt "$deadline" ]]; do
    if ! ps -p "$pid" >/dev/null 2>&1; then
      echo "Tapal exited before main window opened for profile $profile." >&2
      sed -n '1,220p' "$startup_log" >&2
      exit 1
    fi
    sleep 0.5
  done

  if ! grep -q "MainWindow.Opened: completed." "$startup_log"; then
    echo "Tapal did not complete main window startup for profile $profile." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  if [[ "$seed_mailbox" == "1" ]] && ! grep -q "Smoke mailbox seed: completed." "$startup_log"; then
    echo "Tapal did not seed the smoke mailbox for profile $profile." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  if ! grep -q "Render timer fallback: disabled." "$startup_log"; then
    echo "Tapal did not use the normal native render path for profile $profile." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi

  if ! grep -q "MainWindow: smoke window size override applied" "$startup_log"; then
    echo "Tapal did not apply the visual smoke startup window size for profile $profile." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi
}

IFS=',' read -r -a size_specs <<< "$visual_sizes"
captured_profiles=()

for index in "${!size_specs[@]}"; do
  size_spec="${size_specs[$index]}"
  profile="${size_spec%%:*}"
  dimensions="${size_spec#*:}"
  if [[ "$profile" == "$dimensions" ]]; then
    profile="profile$((index + 1))"
  fi

  width="${dimensions%x*}"
  height="${dimensions#*x}"
  if [[ ! "$width" =~ ^[0-9]+$ || ! "$height" =~ ^[0-9]+$ ]]; then
    echo "Invalid TAPAL_VISUAL_SMOKE_SIZES entry '$size_spec'. Use name:WIDTHxHEIGHT." >&2
    exit 2
  fi

  profile_safe="$(printf '%s' "$profile" | tr -c 'A-Za-z0-9._-' '_')"
  capture_path="$capture_dir/tapal-window-$profile_safe.png"

  launch_tapal_for_profile "$profile" "$width" "$height"

  window_info="$(swift - "$pid" "$profile" "$width" "$height" <<'SWIFT'
import ApplicationServices
import AppKit
import CoreGraphics
import Foundation

let pid = Int32(CommandLine.arguments[1])!
let profile = CommandLine.arguments[2]
let requestedWidth = CGFloat(Double(CommandLine.arguments[3])!)
let requestedHeight = CGFloat(Double(CommandLine.arguments[4])!)

func fail(_ message: String) -> Never {
    fputs("\(message)\n", stderr)
    exit(1)
}

func mainDisplayBounds() -> CGRect {
    let bounds = CGDisplayBounds(CGMainDisplayID())
    return bounds.isEmpty
        ? CGRect(x: 0, y: 0, width: 1440, height: 900)
        : bounds
}

func mainScreenVisibleSize() -> CGSize {
    guard let screen = NSScreen.main else {
        return CGSize(width: 1440, height: 900)
    }

    return screen.visibleFrame.size
}

func resizeWithSystemEvents(pid: Int32, profile: String, origin: CGPoint, size: CGSize) {
    let script = """
on run argv
    set targetPid to item 1 of argv as integer
    set targetX to item 2 of argv as integer
    set targetY to item 3 of argv as integer
    set targetWidth to item 4 of argv as integer
    set targetHeight to item 5 of argv as integer

    tell application "System Events"
        set targetProcess to first process whose unix id is targetPid
        set targetWindow to missing value

        repeat with candidateWindow in windows of targetProcess
            try
                if (subrole of candidateWindow as text) is "AXStandardWindow" then
                    set targetWindow to candidateWindow
                    exit repeat
                end if
            end try
        end repeat

        if targetWindow is missing value then
            repeat with candidateWindow in windows of targetProcess
                try
                    set growArea to value of attribute "AXGrowArea" of candidateWindow
                    set targetWindow to candidateWindow
                    exit repeat
                end try
            end repeat
        end if

        if targetWindow is missing value then
            set targetWindow to window 1 of targetProcess
        end if

        set frontmost of targetProcess to true
        delay 0.1
        set position of targetWindow to {targetX, targetY}
        set size of targetWindow to {targetWidth, targetHeight}
    end tell
end run
"""

    let process = Process()
    process.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
    process.arguments = [
        "-e",
        script,
        "\(pid)",
        "\(Int(origin.x.rounded()))",
        "\(Int(origin.y.rounded()))",
        "\(Int(size.width.rounded()))",
        "\(Int(size.height.rounded()))"
    ]

    let errorPipe = Pipe()
    process.standardError = errorPipe

    do {
        try process.run()
        process.waitUntilExit()
    } catch {
        fail("Could not launch System Events resize for profile \(profile): \(error.localizedDescription).")
    }

    if process.terminationStatus != 0 {
        let errorData = errorPipe.fileHandleForReading.readDataToEndOfFile()
        let errorText = String(data: errorData, encoding: .utf8)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? "unknown error"
        fail("Could not resize Tapal window through System Events Accessibility for profile \(profile): \(errorText).")
    }
}

let display = mainDisplayBounds()
let visibleSize = mainScreenVisibleSize()
let targetWidth = min(requestedWidth, max(640, visibleSize.width - 40))
let targetHeight = min(requestedHeight, max(520, visibleSize.height - 80))
let targetOrigin = CGPoint(
    x: display.origin.x + ((display.width - targetWidth) / 2),
    y: display.origin.y + max(20, (display.height - targetHeight) / 2))
let targetSize = CGSize(width: targetWidth, height: targetHeight)

resizeWithSystemEvents(pid: pid, profile: profile, origin: targetOrigin, size: targetSize)
usleep(350_000)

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
    fail("CoreGraphics did not expose an onscreen Tapal window for profile \(profile).")
}

let actualWidth = Int((bounds["Width"] ?? 0).rounded())
let actualHeight = Int((bounds["Height"] ?? 0).rounded())
let widthTolerance = max(24, Int((targetWidth * 0.04).rounded()))
let heightTolerance = max(24, Int((targetHeight * 0.04).rounded()))
let targetWidthInt = Int(targetWidth.rounded())
let targetHeightInt = Int(targetHeight.rounded())
if actualWidth + widthTolerance < targetWidthInt || actualHeight + heightTolerance < targetHeightInt {
    fail("Tapal window fell below target size for profile \(profile): target \(targetWidthInt)x\(targetHeightInt), actual \(actualWidth)x\(actualHeight).")
}

let title = window[kCGWindowName as String] ?? "untitled"
let requested = "\(Int(requestedWidth))x\(Int(requestedHeight))"
let target = "\(Int(targetWidth))x\(Int(targetHeight))"
let actual = "\(actualWidth)x\(actualHeight)"
print("\(windowNumber)\tprofile=\(profile)\ttitle=\(title)\trequested=\(requested)\ttarget=\(target)\tactual=\(actual)\tbounds=\(bounds)")
SWIFT
  )"

  window_id="${window_info%%$'\t'*}"
  window_detail="${window_info#*$'\t'}"
  echo "CoreGraphics window: $window_detail"

  osascript -e 'on run argv
    set targetPid to item 1 of argv as integer
    tell application "System Events"
      set frontmost of (first process whose unix id is targetPid) to true
    end tell
  end run' "$pid" >/dev/null 2>&1 || true
  sleep 0.2

  if ! screencapture -x -l "$window_id" "$capture_path"; then
    echo "macOS refused Tapal window capture for window id $window_id." >&2
    echo "CoreGraphics window enumeration succeeded, but pixel capture is unavailable in this session." >&2
    echo "Grant Screen Recording permission to the runner or use an approved ScreenCaptureKit-based harness." >&2
    exit 1
  fi

  if [[ ! -s "$capture_path" ]]; then
    echo "Tapal window capture was not written at $capture_path" >&2
    exit 1
  fi

  swift - "$capture_path" "$profile" <<'SWIFT'
import CoreGraphics
import Foundation
import ImageIO

let outputPath = CommandLine.arguments[1]
let profile = CommandLine.arguments[2]
let outputURL = URL(fileURLWithPath: outputPath)
guard let imageSource = CGImageSourceCreateWithURL(outputURL as CFURL, nil),
      let image = CGImageSourceCreateImageAtIndex(imageSource, 0, nil) else {
    fputs("Could not read Tapal window PNG for \(profile) at \(outputPath).\n", stderr)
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
    fputs("Could not render Tapal window pixels for \(profile) analysis.\n", stderr)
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
    fputs("Tapal window capture for \(profile) had too few visible pixels.\n", stderr)
    exit(1)
}

let meanLuma = Double(lumaTotal) / Double(sampleCount)
let brightRatio = Double(brightCount) / Double(sampleCount)
let distinctBuckets = buckets.count

print("Captured Tapal window PNG [\(profile)]: \(outputPath)")
print(String(format: "Pixel stats [%@]: %dx%d samples=%d meanLuma=%.2f brightRatio=%.3f colorBuckets=%d", profile, width, height, sampleCount, meanLuma, brightRatio, distinctBuckets))

if meanLuma < 4 || brightRatio < 0.01 || distinctBuckets < 4 {
    fputs("Tapal window capture for \(profile) appears blank or visually degenerate.\n", stderr)
    exit(1)
}
SWIFT

  captured_profiles+=("$profile")
done

echo "Tapal packaged macOS visual smoke passed for $app_path profiles=${captured_profiles[*]}"
