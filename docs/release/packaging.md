# Tapal Packaging

Phase 10 defines the release path for Tapal desktop artifacts. The macOS path is
now DMG-first: local alpha builds produce a drag-to-Applications DMG, and the
same script signs, notarizes, and staples when Apple credentials are available.
The repo does not contain private signing certificates, Apple credentials, or
Windows certificate material, so unsigned local DMGs are development artifacts
only.

## Targets

macOS and Windows below are current desktop release candidates. Linux entries
are retained for local development publishes and are not current production
distribution targets. Mobile release packages are governed separately.

- macOS arm64: `osx-arm64`, `.app bundle inside DMG`
- macOS x64: `osx-x64`, `.app bundle inside DMG`
- Windows x64: `win-x64`, publish directory; signed MSIX or installer wrapper pending
- Windows ARM64: `win-arm64`, publish directory; signed MSIX or installer wrapper pending
- Linux x64: `linux-x64`, publish directory; AppImage/deb/rpm wrapper pending
- Linux arm64: `linux-arm64`, publish directory; AppImage/deb/rpm wrapper pending

The machine-readable target list and scope live in
`packaging/release-manifest.json`. The in-app release-readiness panel is backed
by `Tapal.Release` and counts only current desktop release targets.

## Local macOS DMG

Set `TAPAL_MACOS_BUNDLE_ID` to an explicit bundle identifier before running
either macOS packaging command below. The script has no default and refuses a
missing value before creating package output. A local ad-hoc test identifier
does not approve a shipping identity; resolve owner approval and installed-app
continuity before distribution.

The SDK commands below also require current produced native inputs. Set
`TAPAL_DESKTOP_RID` to the matching macOS RID, `TAPAL_DESKTOP_NATIVE_ROOT`
to its actual admitted SQLCipher producer RUNROOT, and
`TAPAL_SOURCE_MAC_MINIMUM` to the helper minimum selected for that producer.
The package writes this same value into `LSMinimumSystemVersion` and requires
that exact property in the original publish or build-output phase receipt.
The helper input guard compares it with the selected shared SQLCipher source
policy; the current Mac producer targets the manifest's `14.0` minimum. A
standalone helper with no explicit minimum resolves that same captured policy.
These input checks do not prove whole-app macOS 14 compatibility. Finish native
production and the final package/platform checks before relying on a package.

```bash
bash scripts/package-tapal.sh alpha osx-arm64
```

An ordinary package invokes the existing `desktop-publish` phase through
`scripts/tapal-sdk-phase.sh`. The shared bootstrap owns one matching source-feed
preparation, restore and publish, including its source mapping, licenses,
public-signing key and isolated operation/keyed outputs. The package script
checks the resulting phase receipt before copying its publish directory.

`TAPAL_PACKAGE_NO_RESTORE=1` is refused: a separate old restore cannot prove
the current prepared tuple. The explicit build-output fallback below must
provide its genuine completed phase receipt; its `phase-output` reader
validates that existing result and does not perform a new SDK preparation.
This source wiring does not certify package production or native runtime loading.

## macOS Deployment Floor vs. Supported-OS Lifecycle Policy

Tapal enforces a single authoritative macOS compiled deployment floor of **`14.0`**
across build props, owned native libraries, SDK phase packaging, and `Info.plist`:

- **Single authority (`14.0`):** `scripts/package-tapal.sh` and
  `scripts/tapal-sdk-phase.sh` require explicit `TAPAL_SOURCE_MAC_MINIMUM=14.0`,
  propagate `-p:TapalSourceMacMinimumVersion=14.0` to the desktop publish phase,
  and write `<key>LSMinimumSystemVersion</key><string>14.0</string>` into
  `Tapal.app/Contents/Info.plist`. There is no silent `13.0` fallback or
  unencrypted SQLite fallback.
- **Native Mach-O binary alignment (`minos <= 14.0`):** Owned SQLCipher `4.19.0`
  (`libe_sqlcipher.dylib`), `libtapal_source.dylib`, and `libava_mobile_ffi.dylib`
  target `minos 14.0`; `libTapalNotifications.dylib` targets `minos 13.0`; and
  `Tapal` host and `libAvaloniaNative.dylib` target `minos 12.0` (so every shipped
  binary operates cleanly at or below the `14.0` floor).
- **Compiled floor vs. publisher lifecycle matrix:** A `14.0` compiled binary
  floor is distinct from Apple's and .NET 10's current supported-OS lifecycle
  matrix (**`macOS 15` / `macOS 26` / `macOS 27`**), under which `macOS 14` is
  outside current vendor support. Metadata alignment alone does not certify
  untested OS minor/major versions; multi-OS startup verification on physical
  machines remains a post-Mac release gate.

Contributors may select an existing host-cache location through the shared
bootstrap option. The named-role adapter remains unchanged. To select a root
for a package build, run from this repository root and pass the existing plan
and the same admitted native operands directly:

```bash
bash scripts/bootstrap-owned-sdk.sh --host-cache-root /absolute/existing/cache \
  phase "$PWD/scripts/sdk-phases/desktop-package-build.json" \
  -p:Configuration=Release "-p:RuntimeIdentifier=$TAPAL_DESKTOP_RID" \
  "-p:InnvtSqlCipherNativeRoot=$TAPAL_DESKTOP_NATIVE_ROOT" \
  "-p:TapalSourceMacMinimumVersion=$TAPAL_SOURCE_MAC_MINIMUM" \
  -p:InnvtSdkBuildArtifactProfile=desktop
```

Set the native inputs as described above and substitute the actual existing
cache root; neither this example nor a selected path supplies a usable native
producer. Keep the option before the SDK command or `phase`.

The shared Framework validates the root, source identity, same-filesystem
requirement, consumer-output lease and child settlement. Selecting a location
does not create or move the host-cache root, delete old caches, or certify
their contents. A later SDK command still creates its ordinary operation and
keyed build outputs. Omit the option to preserve the existing default location.
It does not apply to the `phase-output` metadata reader.

The output lands in `artifacts/<channel>/<rid>/` and includes:

- `Tapal.app`
- `Tapal-<version>-<rid>.app.zip` (archived with `ditto -c -k --sequesterRsrc --keepParent` without `--norsrc` or `zip`, preserving `__MACOSX` extended attributes and ad-hoc xattr signatures)
- `Tapal-<channel>-<rid>.dmg`
- `PACKAGING-NOTES.txt`

Inside the macOS bundle the user-facing executable is
`Tapal.app/Contents/MacOS/Tapal`. The .NET assembly remains
`Tapal.dll`; the desktop host is published with the product executable name so LaunchServices,
crash reports, and the Dock show `Tapal` instead of `Tapal.App` or the
framework default name.

Unsigned DMGs are valid for local development and QA. Beta/stable distribution
must use signing and notarization.

For a development DMG, the existing `desktop-package-build` phase performs
restore, application-notice capture and the self-contained build under one
owner. After setting the matching native inputs above, choose an existing
private directory for the receipt and substitute its real absolute path below.
Use only the actual successful receipt from that completed phase:

```bash
TAPAL_CHECK_CONFIGURATION=Release TAPAL_DESKTOP_RID=osx-arm64 \
  bash scripts/tapal-sdk-phase.sh desktop-package-build \
  > /absolute/private/path/prepared-desktop-build.actual.json
TAPAL_PACKAGE_USE_BUILD_OUTPUT=1 \
  TAPAL_PACKAGE_PHASE_RECEIPT=/absolute/private/path/prepared-desktop-build.actual.json \
  bash scripts/package-tapal.sh alpha osx-arm64
```

The package reader checks the original Release/RID/self-contained output and
phase custody. A handwritten receipt or a raw build directory is insufficient.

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

The original Avalonia.Native 11.3.16 investigation found that
`CVDisplayLinkCreateWithActiveCGDisplays` for the macOS render timer returned
`-6661` during packaged app startup, before Tapal's main window initialization.
The same machine succeeded with `CVDisplayLinkCreateWithCGDisplay(CGMainDisplayID())`.
The current family is selected from the canonical Innvt source policy and
admitted by the native facade below. This origin story is historical; final
packaged behavior must be checked against the current source and macOS runtime.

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

Build the current patched native dylib before macOS packaging. The existing
`scripts/native/build-patched-avalonia-native.sh` facade admits its sole current
source family against the shared policy, exact commit/tree, original source
hashes, complete declared patch inventory and SDK imports. It uses a fresh
owned stage, applies the exact patches to that source, and joins the source/SDK
children before publishing the original dylib and its source receipt.

The retired compatibility branches and arbitrary version, commit or Numerge
overrides are not supported by this facade. Its `--print-source-policy` option
reports the admitted family; source selection alone does not establish runtime
capability. Keep the selected toolchain, sources and produced artifact custody
for the final package checks.

```bash
scripts/native/build-patched-avalonia-native.sh
```

That script writes:

```text
artifacts/native/avalonia/<version>/libAvaloniaNative.dylib
```

`scripts/package-tapal.sh` requires the exact current original dylib and its
valid source receipt before copying it into
`Tapal.app/Contents/MacOS/libAvaloniaNative.dylib`. Merely finding a file is
insufficient; copied, renamed or historical native artifacts do not satisfy
that admission. `TAPAL_MACOS_AVALONIA_NATIVE_DYLIB` may name the genuine current
artifact, while the build-output fallback still requires the completed phase
receipt shown above.

`PACKAGING-NOTES.txt` records the admitted patched native source family. The
current macOS packaging script requires every export in the original product
table and refuses a missing export; a stock runtime is not a fallback.
The patched runtime alone does not certify macOS interaction. Final-current package, accessibility-child/action, focus,
VoiceOver, and human-style flow checks remain separate release gates.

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
`contacts`, `tasks`, `files`, `assistant`, `composer`, `commands`, and
`shortcuts`; sequences are bounded to 64 steps. The smoke uses the real
view-model commands, waits for each route to render, records a forced-GC
snapshot, and applies the same final seeded resource ceilings. CoreGraphics
verification selects the largest onscreen layer-zero Tapal window and rejects
a result below the supported `1180x760` minimum.

Run the canonical ten-cycle Mail/Calendar/Contacts/Assistant stability gate
after changes to the shell, companion workspaces, typography, themes, or view
retention:

```bash
bash scripts/smoke-macos-workspace-churn.sh artifacts/alpha/osx-arm64/Tapal.app
```

The wrapper uses the seeded 512 MiB managed-memory and 900 MiB working-set
ceilings. `TAPAL_SMOKE_WORKSPACE_CYCLES` may be set from 1 through 16 for a
controlled investigation; the release evidence run uses the default 10.

`TAPAL_SMOKE_ALLOW_AX_GAP=1` weakens the Accessibility window check. Treat
its use as temporary launch-only evidence and a regression against the strict
release gate:

```bash
bash scripts/smoke-macos-packaged-ui.sh artifacts/alpha/osx-arm64/Tapal.app
```

That strict command must pass before the macOS UI is considered production
ready. Earlier local smoke evidence recorded: startup reaches
`MainWindow.Opened: completed`, native diagnostics report
`visible NSWindow count=1`, CoreGraphics sees the `1440x900` Tapal window, and
Accessibility reports
`AX windows: raw-count=1 unique-count=1 roles=["Optional(AXWindow)"]
titles=["Optional(Tapal)"]`. The smoke samples the native accessibility tree
through a bounded startup window and requires two consecutive stable samples,
because macOS may briefly retain a stale launch-cache result after the main
window is installed.
Computer Use review remains a separate human-style certification gate; the
native window smoke does not substitute for mouse, keyboard, focus, VoiceOver,
or screenshot review.
The script defaults temporary app data to `/private/tmp`; override with
`TAPAL_SMOKE_TMPDIR=/path` only when the replacement path is known to work with
LaunchServices.

## Local Publish For Other Platforms

On a supported Linux build host, select the actual matching
`TAPAL_DESKTOP_RID` and `TAPAL_DESKTOP_NATIVE_ROOT` before the development route:

```bash
bash scripts/package-tapal.sh alpha linux-x64
```

Windows x64/ARM64 package targets and the shared Windows SQLCipher producer
source are present. That producer remains unrun; its source alone does not
prove an admitted Windows toolchain, native output, or runtime. Complete the
Tapal helper integration and admit the resulting build and native receipts
before documenting Windows commands as usable. An unsigned loose `alpha`
directory would still not be an installer or MSIX release. The packaging
script refuses Windows `beta` and `stable` until the approved identity and
signed installer route are implemented. Linux wrapper work remains a
separate future release scope.

## Signing Gates

macOS requires:

- `TAPAL_MACOS_CODESIGN_IDENTITY`
- `TAPAL_APPLE_ID`
- `TAPAL_APPLE_TEAM_ID`
- `TAPAL_APPLE_APP_PASSWORD`

For a local alpha package, if only `TAPAL_MACOS_CODESIGN_IDENTITY` is present,
the script codesigns the app bundle and creates the DMG. If the Apple ID, team
ID, and app password are also present, it submits the DMG with `notarytool` and
staples an accepted result. Beta/stable macOS packaging requires all four values,
an isolated RID publish, and a DMG. Before publishing, the script checks the
signed bundle identifier, Developer ID Application authority and configured team,
requires an `Accepted` notarization status, and validates the stapled ticket.
When no Developer ID identity is configured, local alpha `.app` bundles are
still ad-hoc signed after `Info.plist` and resources are staged so macOS sees a
coherent development bundle. These ad-hoc artifacts are not notarized and must
not be distributed outside local testing.

Windows signing inputs are reserved for a future installer/MSIX route:

- `TAPAL_WINDOWS_CERT_PATH`
- `TAPAL_WINDOWS_CERT_PASSWORD`

The current script does not read these inputs or sign Windows output; supplying
them does not promote an `alpha` publish directory to a trusted release. The
private release identity register must first approve the package name,
publisher, signing authority, distribution channel, and installed-data
continuity. The package implementation and exact signed/installed evidence
remain separate release gates.

Linux currently produces development publish directories from the shared
packaging script. AppImage, deb, and rpm wrappers plus repository signing would
need their own future release scope and certification. Linux is not a current
alpha/beta/stable distribution target. The packaging script accepts Linux RIDs
only with the local `alpha` development channel and rejects `beta`/`stable`
before it creates package output.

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

Choose the verification channel explicitly. Alpha checks local DMG structure
only and is not distribution or signing evidence:

```bash
bash scripts/verify-macos-dmg.sh alpha artifacts/alpha/osx-arm64/Tapal-alpha-osx-arm64.dmg
```

Beta and stable verification require the owner-approved expected bundle ID and
Apple team ID, the bundle signature, Gatekeeper assessment, and a valid stapled
notarization ticket on the DMG. Set `TAPAL_MACOS_BUNDLE_ID` and
`TAPAL_APPLE_TEAM_ID` to the approved values before running the verifier:

```bash
bash scripts/verify-macos-dmg.sh beta artifacts/beta/osx-arm64/Tapal-beta-osx-arm64.dmg
```

The verifier also mounts the DMG, checks the package's release channel,
checks for a real `Tapal.app` directory and regular app payload files, validates
`Info.plist`, checks the executable and notification bridge, and confirms the
exact `/Applications` shortcut. The channel field binds the selected checks to
the packaged channel; the beta/stable signature covers that field. The expected
identifier and team must come from an approved release record; supplying
arbitrary values is not approval.
This check does not prove source revision or installed behavior. Preserve the final package hash,
approved identity record, and trust outputs in private release evidence.
