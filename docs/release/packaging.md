# Tapal Packaging

Phase 10 defines the release path for Tapal desktop artifacts. The macOS path is
now DMG-first: local alpha builds produce a drag-to-Applications DMG, and the
same script signs, notarizes, and staples when Apple credentials are available.
The repo does not contain private signing certificates, Apple credentials, or
Windows certificate material, so unsigned local DMGs are development artifacts
only.

## Targets

- macOS arm64: `osx-arm64`, `.app bundle inside DMG`
- macOS x64: `osx-x64`, `.app bundle inside DMG`
- Windows x64: `win-x64`, publish directory; signed MSIX or installer wrapper pending
- Linux x64: `linux-x64`, publish directory; AppImage/deb/rpm wrapper pending
- Linux arm64: `linux-arm64`, publish directory; AppImage/deb/rpm wrapper pending

The machine-readable target list lives in `packaging/release-manifest.json` and
the in-app readiness panel is backed by `Tapal.Release`.

## Local macOS DMG

```bash
bash scripts/package-tapal.sh alpha osx-arm64
```

The output lands in `artifacts/<channel>/<rid>/` and includes:

- `Tapal.app`
- `Tapal-<channel>-<rid>.dmg`
- `PACKAGING-NOTES.txt`

Inside the macOS bundle the user-facing executable is
`Tapal.app/Contents/MacOS/Tapal`. The .NET assembly remains
`Tapal.dll`; the desktop host is published with the product executable name so LaunchServices,
crash reports, and the Dock show `Tapal` instead of `Tapal.App` or the
framework default name.

Unsigned DMGs are valid for local development and QA. Beta/stable distribution
must use signing and notarization.

For a smoke-test DMG from an already-built Release output, use the explicit
development fallback:

```bash
dotnet build src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj --no-restore -c Release -r osx-arm64 --self-contained true --nologo
TAPAL_PACKAGE_USE_BUILD_OUTPUT=1 bash scripts/package-tapal.sh alpha osx-arm64
```

That fallback still uses local build output and is not a distributable
notarized release build, but it must be RID-specific and self-contained. Do not
package the portable `bin/Release/net10.0` output for macOS: it can produce a
bundle that signs and verifies but starts as a background process and fails
Avalonia Native render-timer initialization. When this fallback copies
RID-specific Release build output, the packaging script prunes non-macOS runtime
folders before signing so the local `.app` contains only `osx` and target-RID
runtime assets. It also strips copied extended attributes before codesigning so
local quarantine/provenance metadata from source assets cannot become part of
the staged bundle.

## macOS Avalonia Native Patch Set

Avalonia.Native 11.3.16 uses `CVDisplayLinkCreateWithActiveCGDisplays` for the
macOS render timer. On the current macOS 26.5 test machine that call returned
`-6661` during packaged app startup, before Tapal's main window initialization.
The same machine succeeded with `CVDisplayLinkCreateWithCGDisplay(CGMainDisplayID())`.

Tapal also patches the macOS native window bridge to explicitly expose
`AvnWindow` as an `NSAccessibilityWindowRole` top-level accessibility element,
patches the application-level Accessibility window attributes to return visible,
non-minimized native windows, and exposes
`TapalInstallAvaloniaNativeAccessibilityBridge` so the managed app can force the
bridge after the main window is shown. The application-level bridge also
returns a stable synthetic `AXWindow` with title, enabled, focused, main,
position, and size attributes so strict packaged AX smoke and Computer Use
visual inspection can attach to the app.

Tapal carries these source patches at:

```text
patches/avalonia-native/macos-accessibility-application-windows.patch
patches/avalonia-native/macos-accessibility-window-role.patch
patches/avalonia-native/macos-cvdisplaylink-main-display-fallback.patch
```

Build the patched native dylib before macOS packaging. The build script applies
every `.patch` file in `patches/avalonia-native/` in sorted order, and checks
whether a patch is already applied before attempting to apply it. That order is
important because native source patches can be additive and must remain
idempotent across repeated local builds.

```bash
scripts/native/build-patched-avalonia-native.sh
```

That script writes:

```text
artifacts/native/avalonia/<version>/libAvaloniaNative.dylib
```

`scripts/package-tapal.sh` automatically overlays that dylib into
`Tapal.app/Contents/MacOS/libAvaloniaNative.dylib` when the artifact exists.
For a one-off build, set:

```bash
TAPAL_MACOS_AVALONIA_NATIVE_DYLIB=/absolute/path/to/libAvaloniaNative.dylib \
  TAPAL_PACKAGE_USE_BUILD_OUTPUT=1 \
  bash scripts/package-tapal.sh alpha osx-arm64
```

`PACKAGING-NOTES.txt` records whether a package used the stock NuGet
Avalonia.Native runtime or the patched native runtime. Release candidates must
use the patched runtime until Avalonia upstream replaces the deprecated/failing
timer path and Tapal has a first-class upstreamable Accessibility path. The
patched runtime is necessary but not yet sufficient for macOS UI readiness:
strict AXWindow smoke passes, but the first-run controls must still be exposed
as real accessible children/actions before Computer Use can click through the
flow.

## macOS UserNotifications Bridge

Tapal packages an in-process Objective-C bridge for app-owned local
notifications. It replaces the earlier `osascript` fallback and exposes
authorization status/request, accepted notification delivery, foreground
presentation, and badge updates through `IPlatformServices`.

Build and probe it without requesting permission or delivering a notification:

```bash
scripts/native/build-macos-notification-bridge.sh osx-arm64
scripts/smoke-macos-notification-bridge.sh
```

The bridge artifact is written to:

```text
artifacts/native/notifications/<rid>/libTapalNotifications.dylib
```

`scripts/package-tapal.sh` rebuilds and embeds the bridge in
`Tapal.app/Contents/MacOS`. `scripts/verify-macos-dmg.sh` fails when the bridge
is absent. A one-off prebuilt bridge can be selected with
`TAPAL_MACOS_NOTIFICATION_DYLIB`, but release evidence must prove the selected
binary's architecture, strict signature integrity, Apple framework dependency
set, and exact packaged hash.

## Packaged macOS UI Smoke

After packaging and DMG verification, run the packaged UI smoke from a normal
macOS GUI-capable shell outside the shell sandbox:

```bash
bash scripts/smoke-macos-packaged-ui.sh artifacts/alpha/osx-arm64/Tapal.app
```

The smoke sets a temporary LaunchServices `TAPAL_HOME` with `launchctl`, launches
`Tapal.app` through direct `open -n "$app_path"`, waits for
`MainWindow.Opened: completed.`, verifies the normal native render path,
confirms CoreGraphics exposes an onscreen `Tapal` window, and checks that the
Accessibility tree exposes an `AXWindow`. It also forces a diagnostic full GC
and enforces package-startup ceilings for managed memory and working set. The
default ceilings are 200 MiB/600 MiB for first run and 512 MiB/900 MiB for the
seeded daily-mail fixture. Controlled investigations can override them with
`TAPAL_SMOKE_MAX_MANAGED_BYTES` and `TAPAL_SMOKE_MAX_WORKING_SET_BYTES`; release
evidence must record any override and its justification.

For route-retention and churn checks, set `TAPAL_SMOKE_SEED_MAILBOX=1` and pass
a comma-separated sequence through `TAPAL_SMOKE_WORKSPACE_SEQUENCE`. Supported
routes are `mail`, `clean`, `providers`, `audit`, `settings`, `calendar`,
`contacts`, `assistant`, `composer`, `commands`, and `shortcuts`; sequences are
bounded to 64 steps. The smoke uses the real view-model commands, waits for each
route to render, records a forced-GC snapshot, and applies the same final seeded
resource ceilings. CoreGraphics verification selects the largest onscreen
layer-zero Tapal window and rejects a result below the supported `1180x760`
minimum.

Run the canonical ten-cycle Mail/Calendar/Contacts/Assistant stability gate
after changes to the shell, companion workspaces, typography, themes, or view
retention:

```bash
bash scripts/smoke-macos-workspace-churn.sh artifacts/alpha/osx-arm64/Tapal.app
```

The wrapper uses the seeded 512 MiB managed-memory and 900 MiB working-set
ceilings. `TAPAL_SMOKE_WORKSPACE_CYCLES` may be set from 1 through 16 for a
controlled investigation; the release evidence run uses the default 10.

`TAPAL_SMOKE_ALLOW_AX_GAP=1` should not be needed for the current package. Treat
any future use of it as temporary launch-only evidence and a regression against
the strict release gate:

```bash
bash scripts/smoke-macos-packaged-ui.sh artifacts/alpha/osx-arm64/Tapal.app
```

That strict command must pass before the macOS UI is considered production
ready. Current narrowed evidence is: startup reaches
`MainWindow.Opened: completed`, native diagnostics report
`visible NSWindow count=1`, CoreGraphics sees the `1440x900` Tapal window, and
Accessibility reports
`AX windows: count=1 roles=["Optional(AXWindow)"] titles=["Optional(Tapal)"]`.
Computer Use review remains a separate human-style certification gate; the
native window smoke does not substitute for mouse, keyboard, focus, VoiceOver,
or screenshot review.
The script defaults temporary app data to `/private/tmp`; override with
`TAPAL_SMOKE_TMPDIR=/path` only when the replacement path is known to work with
LaunchServices.

## Local Publish For Other Platforms

```bash
bash scripts/package-tapal.sh alpha win-x64
bash scripts/package-tapal.sh alpha linux-x64
```

Non-macOS targets still produce publish output for now. Installer wrapping for
Windows and Linux remains in the broader release-hardening roadmap.

## Signing Gates

macOS requires:

- `TAPAL_MACOS_CODESIGN_IDENTITY`
- `TAPAL_APPLE_ID`
- `TAPAL_APPLE_TEAM_ID`
- `TAPAL_APPLE_APP_PASSWORD`

If only `TAPAL_MACOS_CODESIGN_IDENTITY` is present, the script codesigns the app
bundle and creates the DMG. If the Apple ID, team ID, and app password are also
present, it submits the DMG with `notarytool` and staples the accepted result.
When no Developer ID identity is configured, local alpha `.app` bundles are
still ad-hoc signed after `Info.plist` and resources are staged so macOS sees a
coherent development bundle. These ad-hoc artifacts are not notarized and must
not be distributed outside local testing.

Windows requires:

- `TAPAL_WINDOWS_CERT_PATH`
- `TAPAL_WINDOWS_CERT_PASSWORD`

Linux currently produces publish directories from the shared packaging script.
AppImage, deb, and rpm wrappers plus repository signing can be added later, but
the Phase 10 baseline does not block alpha on Linux GPG material.

## Release Check

```bash
bash scripts/release-readiness.sh
```

The readiness check restores, builds, tests, runs formatting checks, and validates
the packaging script syntax.

Every release candidate also needs dated release notes, migration notes, known
limitations, and provider-certification status. The current alpha record lives
in `docs/release/0.3.0-alpha-release-notes.md`.

## DMG Verification

```bash
bash scripts/verify-macos-dmg.sh artifacts/alpha/osx-arm64/Tapal-alpha-osx-arm64.dmg
```

The verifier mounts the DMG, checks for `Tapal.app`, validates `Info.plist`,
checks the executable, and confirms the Applications shortcut. Set
`TAPAL_VERIFY_SIGNING=1` to run `codesign` and `spctl` checks.
