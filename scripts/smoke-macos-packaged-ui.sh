#!/usr/bin/env bash
set -euo pipefail

# Human preview is one scoped child of the existing shared process owner.
# Keep the old automated certification route separate; it still has its own
# source/runtime obligations and is not a prerequisite to this bounded route.
if [[ "${1:-}" == "--human-preview" ]]; then
  shift
  exec "${TAPAL_PYTHON:-python3}" "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)/macos-human-preview.py" "$@"
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app_path="${1:-$root/artifacts/alpha/osx-arm64/Tapal.app}"
if [[ "$app_path" != /* ]]; then
  app_path="$root/$app_path"
fi
allow_ax_gap="${TAPAL_SMOKE_ALLOW_AX_GAP:-0}"
keep_app="${TAPAL_SMOKE_KEEP_APP:-0}"
seed_mailbox="${TAPAL_SMOKE_SEED_MAILBOX:-0}"
workspace_sequence="${TAPAL_SMOKE_WORKSPACE_SEQUENCE:-}"
smoke_tmp_root="${TAPAL_SMOKE_TMPDIR:-/private/tmp}"
if [[ "$seed_mailbox" == "1" ]]; then
  default_max_managed_bytes=536870912
  default_max_working_set_bytes=943718400
else
  default_max_managed_bytes=209715200
  default_max_working_set_bytes=629145600
fi
max_managed_bytes="${TAPAL_SMOKE_MAX_MANAGED_BYTES:-$default_max_managed_bytes}"
max_working_set_bytes="${TAPAL_SMOKE_MAX_WORKING_SET_BYTES:-$default_max_working_set_bytes}"
home_dir="$(mktemp -d "$smoke_tmp_root/tapal-macos-ui-smoke.XXXXXX")"
startup_log="$home_dir/logs/startup.log"
pid=""
previous_tapal_home="$(launchctl getenv TAPAL_HOME 2>/dev/null || true)"
previous_smoke_seed_mailbox="$(launchctl getenv TAPAL_SMOKE_SEED_MAILBOX 2>/dev/null || true)"
previous_smoke_resource_trace="$(launchctl getenv TAPAL_SMOKE_RESOURCE_TRACE 2>/dev/null || true)"
previous_smoke_workspace_sequence="$(launchctl getenv TAPAL_SMOKE_WORKSPACE_SEQUENCE 2>/dev/null || true)"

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
  if [[ -n "$previous_smoke_resource_trace" ]]; then
    launchctl setenv TAPAL_SMOKE_RESOURCE_TRACE "$previous_smoke_resource_trace" >/dev/null 2>&1 || true
  else
    launchctl unsetenv TAPAL_SMOKE_RESOURCE_TRACE >/dev/null 2>&1 || true
  fi
  if [[ -n "$previous_smoke_workspace_sequence" ]]; then
    launchctl setenv TAPAL_SMOKE_WORKSPACE_SEQUENCE "$previous_smoke_workspace_sequence" >/dev/null 2>&1 || true
  else
    launchctl unsetenv TAPAL_SMOKE_WORKSPACE_SEQUENCE >/dev/null 2>&1 || true
  fi
  if [[ "$keep_app" != "1" ]]; then
    rm -rf "$home_dir"
  else
    echo "Smoke TAPAL_HOME kept at: $home_dir"
  fi
}
trap cleanup EXIT

if [[ ! -d "$app_path" ]]; then
  echo "Tapal.app not found: $app_path" >&2
  exit 2
fi

if [[ -n "$workspace_sequence" && "$seed_mailbox" != "1" ]]; then
  echo "TAPAL_SMOKE_WORKSPACE_SEQUENCE requires TAPAL_SMOKE_SEED_MAILBOX=1." >&2
  exit 2
fi

workspace_step_count=0
if [[ -n "$workspace_sequence" ]]; then
  IFS=',' read -r -a workspace_steps <<<"$workspace_sequence"
  workspace_step_count="${#workspace_steps[@]}"
fi

launchctl setenv TAPAL_HOME "$home_dir"
launchctl setenv TAPAL_SMOKE_RESOURCE_TRACE "1"
if [[ "$seed_mailbox" == "1" ]]; then
  launchctl setenv TAPAL_SMOKE_SEED_MAILBOX "1"
else
  launchctl unsetenv TAPAL_SMOKE_SEED_MAILBOX >/dev/null 2>&1 || true
fi
if [[ -n "$workspace_sequence" ]]; then
  launchctl setenv TAPAL_SMOKE_WORKSPACE_SEQUENCE "$workspace_sequence"
else
  launchctl unsetenv TAPAL_SMOKE_WORKSPACE_SEQUENCE >/dev/null 2>&1 || true
fi
open -n "$app_path"

deadline=$((SECONDS + 20))
while [[ ! -f "$startup_log" && "$SECONDS" -lt "$deadline" ]]; do
  sleep 0.25
done

if [[ ! -f "$startup_log" ]]; then
  echo "Startup log was not created at $startup_log. Built-in pre-bootstrap startup.log writes remain disabled until TAPAL_STARTUP_TRACE=1 is paired with an admitted private DiagnosticSink writer." >&2
  exit 2
fi

pid="$(sed -n 's/.*pid=\([0-9][0-9]*\).*/\1/p' "$startup_log" | head -1)"
if [[ -z "$pid" ]]; then
  echo "Could not read Tapal pid from $startup_log" >&2
  exit 1
fi

startup_timeout_seconds=$((30 + (workspace_step_count * 3)))
deadline=$((SECONDS + startup_timeout_seconds))
while ! grep -q "MainWindow.Opened: completed." "$startup_log" && [[ "$SECONDS" -lt "$deadline" ]]; do
  if ! ps -p "$pid" >/dev/null 2>&1; then
    echo "Tapal exited before main window opened." >&2
    sed -n '1,220p' "$startup_log" >&2
    exit 1
  fi
  sleep 0.5
done

if ! grep -q "MainWindow.Opened: completed." "$startup_log"; then
  echo "Tapal did not complete main window startup." >&2
  sed -n '1,220p' "$startup_log" >&2
  exit 1
fi

if [[ "$seed_mailbox" == "1" ]] && ! grep -q "Smoke mailbox seed: completed." "$startup_log"; then
  echo "Tapal did not seed the smoke mailbox." >&2
  sed -n '1,220p' "$startup_log" >&2
  exit 1
fi

if [[ -n "$workspace_sequence" ]]; then
  workspace_timeout_seconds=$((30 + (workspace_step_count * 3)))
  deadline=$((SECONDS + workspace_timeout_seconds))
  while ! grep -q "Smoke workspace sequence: completed;" "$startup_log" && [[ "$SECONDS" -lt "$deadline" ]]; do
    if ! ps -p "$pid" >/dev/null 2>&1; then
      echo "Tapal exited before completing the requested smoke workspace sequence." >&2
      sed -n '1,260p' "$startup_log" >&2
      exit 1
    fi
    sleep 0.5
  done

  if ! grep -q "Smoke workspace sequence: completed;" "$startup_log"; then
    echo "Tapal did not complete the requested smoke workspace sequence." >&2
    sed -n '1,260p' "$startup_log" >&2
    exit 1
  fi
fi

if ! grep -q "Render timer fallback: disabled." "$startup_log"; then
  echo "Tapal did not use the normal native render path." >&2
  sed -n '1,220p' "$startup_log" >&2
  exit 1
fi

if ! grep -q "Resource snapshot: stage=main-window-opened;" "$startup_log"; then
  echo "Tapal did not emit the smoke resource snapshot." >&2
  sed -n '1,220p' "$startup_log" >&2
  exit 1
fi

if ! grep -q "Resource snapshot: stage=main-window-opened-after-full-gc; forcedFullGc=True;" "$startup_log"; then
  echo "Tapal did not emit the post-GC smoke resource snapshot." >&2
  sed -n '1,220p' "$startup_log" >&2
  exit 1
fi

if [[ ! "$max_managed_bytes" =~ ^[0-9]+$ || ! "$max_working_set_bytes" =~ ^[0-9]+$ ]]; then
  echo "Smoke resource budgets must be non-negative integer byte counts." >&2
  exit 2
fi

resource_snapshot="$(grep "Resource snapshot: stage=main-window-opened-after-full-gc; forcedFullGc=True;" "$startup_log" | tail -1)"
managed_bytes="$(sed -n 's/.*managedTotalBytes=\([0-9][0-9]*\).*/\1/p' <<<"$resource_snapshot")"
working_set_bytes="$(sed -n 's/.*workingSetBytes=\([0-9][0-9]*\).*/\1/p' <<<"$resource_snapshot")"

if [[ -z "$managed_bytes" || -z "$working_set_bytes" ]]; then
  echo "Could not parse the post-GC smoke resource snapshot." >&2
  echo "$resource_snapshot" >&2
  exit 1
fi

if (( managed_bytes > max_managed_bytes )); then
  echo "Tapal exceeded the packaged managed-memory budget: $managed_bytes > $max_managed_bytes bytes." >&2
  exit 1
fi

if (( working_set_bytes > max_working_set_bytes )); then
  echo "Tapal exceeded the packaged working-set budget: $working_set_bytes > $max_working_set_bytes bytes." >&2
  exit 1
fi

echo "Resource budget: managed=$managed_bytes/$max_managed_bytes working-set=$working_set_bytes/$max_working_set_bytes bytes"

swift -e '
import CoreGraphics
import Foundation

let pid = Int32(CommandLine.arguments[1])!
let windows = (CGWindowListCopyWindowInfo(CGWindowListOption(arrayLiteral: .optionAll), kCGNullWindowID) as? [[String: Any]] ?? [])
    .filter { ($0[kCGWindowOwnerPID as String] as? Int32) == pid && ($0[kCGWindowLayer as String] as? Int) == 0 }
let onscreenWindows = windows.filter { ($0[kCGWindowIsOnscreen as String] as? Int) == 1 }
let candidates = onscreenWindows.isEmpty ? windows : onscreenWindows
func area(_ window: [String: Any]) -> Double {
    let bounds = window[kCGWindowBounds as String] as? [String: Any] ?? [:]
    let width = bounds["Width"] as? Double ?? 0
    let height = bounds["Height"] as? Double ?? 0
    return width * height
}

guard let window = candidates.max(by: { area($0) < area($1) }) else {
    fputs("CoreGraphics did not expose an onscreen Tapal window.\n", stderr)
    exit(1)
}

let bounds = window[kCGWindowBounds as String] as? [String: Any] ?? [:]
let width = bounds["Width"] as? Double ?? 0
let height = bounds["Height"] as? Double ?? 0
guard width >= 1180 && height >= 760 else {
    fputs("CoreGraphics Tapal window fell below the supported 1180x760 minimum: \(width)x\(height).\n", stderr)
    exit(1)
}

print("CoreGraphics window: \(window[kCGWindowName as String] ?? "untitled") \(window[kCGWindowBounds as String] ?? [:])")
' "$pid"

ax_output=""
ax_status=4
ax_stable_samples=0
# AppKit can take several seconds to invalidate a pre-bridge AX window cache.
# Keep the gate bounded, but allow enough samples to observe two stable results.
for _ in {1..32}; do
  current_ax_output="$(swift -e '
import ApplicationServices
import Foundation

func attribute(_ element: AXUIElement, _ name: String) -> CFTypeRef? {
    var value: CFTypeRef?
    let result = AXUIElementCopyAttributeValue(element, name as CFString, &value)
    return result.rawValue == 0 ? value : nil
}

let pid = Int32(CommandLine.arguments[1])!
let app = AXUIElementCreateApplication(pid)
let windows = attribute(app, kAXWindowsAttribute) as? [AXUIElement] ?? []
var uniqueWindows: [AXUIElement] = []
for window in windows where !uniqueWindows.contains(where: { CFEqual($0, window) }) {
    uniqueWindows.append(window)
}
let roles = uniqueWindows.map { String(describing: attribute($0, kAXRoleAttribute)) }
let titles = uniqueWindows.map { String(describing: attribute($0, kAXTitleAttribute)) }
print("AX windows: raw-count=\(windows.count) unique-count=\(uniqueWindows.count) roles=\(roles) titles=\(titles)")

if uniqueWindows.count != 1 || !roles[0].contains("AXWindow") {
    exit(4)
}
' "$pid" 2>&1)" && current_ax_status=0 || current_ax_status=$?

  ax_output="$current_ax_output"
  ax_status="$current_ax_status"
  if [[ "$ax_status" == "0" ]]; then
    ax_stable_samples=$((ax_stable_samples + 1))
    if [[ "$ax_stable_samples" -ge 2 ]]; then
      break
    fi
  else
    ax_stable_samples=0
  fi

  sleep 0.25
done

echo "$ax_output"

if [[ "$ax_status" != "0" ]]; then
  if [[ "$allow_ax_gap" == "1" ]]; then
    echo "AX/Computer Use window gate failed but TAPAL_SMOKE_ALLOW_AX_GAP=1 is set."
  else
    echo "AX/Computer Use window gate failed. Set TAPAL_SMOKE_ALLOW_AX_GAP=1 only for temporary launch-only evidence." >&2
    exit "$ax_status"
  fi
fi

echo "Tapal packaged macOS UI smoke passed for $app_path"
