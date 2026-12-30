# Native Mobile Platform Foundations

Date: 2026-07-19

> Resolution note (2026-07-20): the Android 16 KB blocker recorded in this
> historical slice is resolved by the CI-enforced APK/AAB work in
> `2026-07-20-android-16kb-page-compatibility.md`. Other remaining gates in this
> report are unchanged unless superseded by later evidence.

> Resolution note (2026-08-02): the phone-shell, simulator interaction,
> Android notification/reminder, Android read-only FileProvider, iOS
> UserNotifications, and iOS document-controller handoff gaps recorded here are
> now locally resolved and human-tested. See
> `2026-08-02-native-mobile-notification-and-file-handoff.md`. Physical-device,
> OAuth callback, complete accessibility/background, trusted-signing, and store
> certification gates remain open.

## Scope

This slice removes the desktop-platform fallback from Android and iOS startup.
Each thin host now supplies a native `IPlatformServices` implementation to the
shared Bootstrap composition root while retaining the existing project-reference
rules.

Implemented:

- Android sandbox data, configuration, cache, and log paths.
- Android Keystore-backed AES-GCM master key with encrypted private preference
  records, hashed logical names, record-name associated data, authenticated
  reads, and explicit corruption failure.
- iOS sandbox data, configuration, cache, and log paths.
- iOS Keychain generic-password records using
  `AfterFirstUnlockThisDeviceOnly`, hashed logical names, update/delete
  handling, and managed secret-buffer clearing.
- Android activity pause/resume and configuration preference forwarding.
- iOS Avalonia activation/deactivation forwarding.
- Shared network, lifecycle, dark-theme, reduced-motion, and notification-
  activation state publication.
- Safe HTTP/HTTPS browser handoff on both mobile platforms.
- Explicit fail-closed results for mobile notifications and local-file handoff
  until their dedicated native slices are implemented.
- Responsive single-column first-run layout for compact mobile viewports,
  including wrapped headings, a two-by-two architecture map, and full-width
  primary actions.
- Android AppCompat launch theme, single-top activity behavior, and explicit
  exclusion of private app data from Android backup.
- Authenticated blob envelope v2. Its one-byte authenticated terminal avoids a
  .NET Android `AesGcm` zero-input native abort while retaining desktop reads
  and automatic migration of v1 blobs.

## Verification

- Android Release build: passed with zero errors. The two pre-existing
  SkiaSharp Android 16 KB page-alignment warnings remain open.
- iPhone/iPad simulator Release build: passed with zero errors using one
  MSBuild node and `AotCompileMaxDegreeOfParallelism=1`. An initial parallel
  AOT pass emitted the existing 99 trimming warnings and two native workers
  exited while compiling `System.Net.Http` and `System.Text.Json`; the
  controlled retry completed the same linked input and final bundle with no
  product-code changes. The single-worker limit is now the overridable iOS
  project default.
- Desktop Release solution build with CI analyzers: passed with zero warnings
  and zero errors.
- Unit suite: 140 passed, including authenticated-blob round trip, corruption,
  path binding, and plaintext migration coverage.
- UI suite: 303 passed, including compact mobile layout and native platform-
  composition coverage.
- Architecture suite: 15 passed, including the Android launch-theme and backup-
  policy guard.
- Contract suite: 4 passed.
- Integration suite: 223 passed.
- `git diff --check`: passed.

### iOS hands-on smoke

- Fresh install on an iPhone 17 Pro, iOS 26.5 simulator.
- Clean Release bundle launched as PID `47985` and remained resident after the
  first-run screen settled.
- The initial simulator screenshot exposed a clipped desktop onboarding layout.
  Root-view size handling, compact grid reflow, title wrapping, action stacking,
  and scroll-indicator spacing were corrected and visually rechecked at
  1206 x 2622 pixels.
- Final first-run screenshot:
  `/private/tmp/tapal-ios-smoke-final.png`.
- A terminate/relaunch persistence check started PID `65749`; the app remained
  resident and reopened the Keychain-backed encrypted local store.
- The final exact-source Release bundle using the checked-in single-worker AOT
  default was clean-installed, launched as PID `7603`, remained resident after
  startup, and rendered without clipping.
  Final exact-source screenshot:
  `/private/tmp/tapal-ios-smoke-exact-source.png`.
- Computer Use inspected and switched to the Tapal simulator window. Coordinate
  input could not be completed because the plugin mapped the three-display Mac
  origins incorrectly; this is recorded as an input-tool limitation, not as a
  passed iOS interaction test.

### Android hands-on smoke

- Fresh install on a Pixel 9 Pro, Android 15/API 35 arm64 emulator at
  1280 x 2856 pixels.
- The first run exposed a missing AppCompat activity theme and crashed before
  first render. The native theme and Android backup policy were added, after
  which first-run rendering succeeded with no fatal log.
- Tapping `Try Sample Mail` then exposed a .NET Android native abort caused by
  encrypting a zero-byte authenticated blob terminal. Blob envelope v2 replaced
  that terminal with a one-byte authenticated marker.
- The same clean-install, launch, and tap sequence then succeeded. Tapal stayed
  alive as PID `7340`, displayed five local sample messages, and emitted no
  `AndroidRuntime`, `monodroid`, `DOTNET`, or `libc` fatal diagnostics.
- First-run screenshot:
  `/private/tmp/tapal-android-smoke-fixed.png`.
- Post-navigation screenshot:
  `/private/tmp/tapal-android-sample-mail-fixed.png`.
- A force-stop/cold-relaunch persistence check started PID `7618`, retained the
  sample mailbox, reopened the Keystore-backed encrypted store, and emitted no
  fatal diagnostics.

### Human-visible follow-up

The Android post-navigation screenshot proves that the mailbox shell is not yet
phone-native. The compact onboarding is usable, but the main workspace still
shows a desktop-style account pane beside the app-wide workspace rail; the
message list and reading pane are not the primary phone surface, and the global
toolbar clips horizontally. This is a blocking input to the next responsive
mailbox-shell slice and is not represented as complete in this evidence.

The local iOS workload is pinned for Xcode 26.5 while the machine currently
selects Xcode 26.6. The project intentionally disables Xcode-version validation
outside CI; the protected Apple workflow is the authoritative matched-toolchain
gate.

## Remaining Gates

This slice does not claim mobile production readiness. Still required:

- Android and iOS native notification permission, delivery, scheduling,
  activation, and badges.
- Mobile OAuth browser and callback routing suitable for registered native-app
  redirect URIs.
- Android content-provider and iOS document-controller safe file handoff.
- Native accessibility adapters beyond Avalonia's shared semantics.
- Background execution policy, push delivery, and OS task scheduling.
- iOS interaction coverage beyond startup/restart, once coordinate input is
  available on the current multi-display host.
- Phone-native mailbox navigation and compact global-toolbar behavior.
- Physical Android phone/tablet and iPhone/iPad testing.
- Android 16 KB native-library alignment resolution.
- iOS trimming/AOT source-generation and preservation work.
- Signing, entitlements, store packaging, and review evidence.
