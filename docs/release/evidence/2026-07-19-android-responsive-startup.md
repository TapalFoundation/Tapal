# Android Responsive Startup And Reader Input

Date: 2026-07-19

> Resolution note (2026-07-20): the Android 16 KB blocker recorded in this
> historical slice is resolved by the CI-enforced APK/AAB work in
> `2026-07-20-android-16kb-page-compatibility.md`. Other remaining gates in this
> report are unchanged unless superseded by later evidence.

## Scope

This slice removes the Android Release cold-start and compact message-reader
ANRs found during the phone and tablet mailbox-shell audits. It changes only
the public Avalonia App repository, preserving the Kanakkupilla-style workspace
boundary in which App, Server, Website, and Tools are independent repositories.

Implemented:

- A first-frame startup foundation for encrypted local storage, onboarding,
  demo-data cleanup, smoke-data policy, and agent-audit restoration.
- Deferred mailbox, preference, reminder, provider, MCP, and notification
  initialization after the first render opportunity.
- Background-priority dispatcher yields between startup stages so long local
  work cannot monopolize Android's UI event loop.
- Background sync startup only after every deferred initialization stage has
  completed.
- Compact message opening queued after pointer and keyboard input returns.
- Message-record and reader-detail loading deferred beyond the input event.
- Privacy-safe Android logcat stage markers with no message content, address,
  token, credential, local path, or account identifier.
- Regression coverage for staged startup, storage recovery, compact mailbox
  behavior, and deferred reader input.

## Root Cause

The original Release build constructed dependency injection, the main view
model, and the deferred XAML view in under 0.4 seconds. The attached-view
handler then awaited the entire mailbox bootstrap on Android's UI context.
Encrypted-store and onboarding work took about 2.3 seconds, account and mailbox
restoration about 6.1 seconds, runtime initialization about 2.1 seconds, and
notification checks about 3.8 seconds. Android reported a focus-event ANR once
the main thread remained unavailable for five seconds.

The compact reader had a separate failure. A message-row pointer event directly
executed reader navigation and database/detail work. Opening a synthetic message
therefore blocked a motion event long enough for Android to report another ANR.

## Before And After

| Scenario | Before | Final Release result |
| --- | --- | --- |
| Fresh phone launch | First display 2.861 s; focus event blocked 14.925 s; ANR at 5 s | First display 3.630 s; foundation 3.614 s; no ANR |
| Repeated phone launch | Another focus event blocked 14.292 s | 2.484 s, 2.660 s, and 2.306 s to first display; no ANR |
| Existing synthetic mailbox restore | UI unavailable during full bootstrap | UI rendered first; full deferred restore completed in 17.764 s |
| First compact message open | Motion-event ANR | Queued open completed in 77 ms; no ANR |
| Second compact message open | Motion-event ANR risk repeated | Input returned in 88 ms; reader completed in about 1.103 s; no ANR |
| Tablet launch | Focus-event ANR in prior Release build | 3.486 s to first display; 1280 DIP tablet mode; no ANR |

The full synthetic mailbox restore is still too slow for a production target.
This slice makes that work responsive and cancellable by scheduling policy; it
does not claim the background work is fully optimized.

## Hands-On Matrix

Test environment:

- Pixel 9 Pro Android 15/API 35 arm64 emulator.
- Signed, self-contained arm64 Android Release APK.
- Physical phone viewport: 1280 x 2856 pixels at density 480.
- Reversible tablet viewport: 2560 x 1600 pixels at density 320, producing a
  1280 x 800 device-independent tablet surface.
- Synthetic Sample Mail only. No real account, authentication, provider
  mutation, message send, deletion, attachment export, or remote content was
  used.

Accepted phone flows:

- Cleared Tapal application data and cold-launched into welcoming onboarding.
- Entered `Try Sample Mail` and waited for five synthetic messages and three
  unread messages to settle.
- Opened the first message, returned through `Back to conversations`, and
  opened a different message.
- Confirmed sender, subject, actions, body, and attachment controls rendered.
- Repeated three existing-data cold starts.
- Confirmed no `ANR in com.tapal.app`, `Input dispatching timed out`, or
  Android focus/motion-event timeout in the isolated logs.

Accepted tablet flows:

- Applied the reversible tablet viewport and cold-launched the same Release
  package.
- Confirmed Tapal selected `Tablet` mode at 1280 DIP.
- Confirmed account switcher, Conversation List, Content Workspace, reader,
  command bar, message actions, attachment controls, and status content
  rendered without incoherent overlap.
- Waited for deferred startup completion and confirmed no ANR.
- Restored the emulator's physical size and density after the test.

Computer Use was initialized and asked to attach to the Android emulator. The
QEMU process is not registered as a macOS accessibility application, so the
plugin could not obtain an app state. Native Android `adb` input, screenshots,
package resolution, launch timing, and logcat were used for the completed
human-style interaction path. This limitation is recorded rather than
representing the fallback as Computer Use coverage.

## Visual Evidence

Clean phone onboarding:

![Tapal Android onboarding after staged startup](images/android-responsive-startup/tapal-android-final-onboarding.png)

Settled synthetic mailbox:

![Tapal Android synthetic mailbox](images/android-responsive-startup/tapal-android-final-sample-mail.png)

Compact message reader:

![Tapal Android compact message reader](images/android-responsive-startup/tapal-android-final-reader.png)

Tablet mailbox and reader:

![Tapal Android tablet mailbox and reader](images/android-responsive-startup/tapal-android-final-tablet.png)

## Artifact Integrity

Final arm64 signed APK:

- Path: `src/Tapal.Platform.Android/bin/Release/net10.0-android/android-arm64/com.tapal.app-Signed.apk`.
- SHA-256: `7f27d2956066535ee177fc2e075b12dce20ed3e5b431182c358555e3102d8775`.

## Verification

- Focused staged-startup, compact-mailbox, and compact-reader regressions:
  3 passed, 0 failed.
- Storage-recovery regression: passed.
- Full exact-source automated aggregate: 694 passed, 0 failed, 0 skipped.
  This comprises 15 architecture, 4 contract, 223 integration, 309 UI, and
  143 unit tests.
- Desktop solution Release build: 0 warnings, 0 errors.
- Android arm64 Release build: passed.
- Android multi-ABI Release build: 0 errors and the two known SkiaSharp 2.88.9
  `XA0141` Android 16 KB page-size warnings.
- Format, production-plan, canonical-status, theme, provider-matrix,
  human-smoke-schema, stress/security-schema, sensitive-content, and
  public-tree export gates: passed.
- Kanakkupilla-style workspace organization validator: 57 passed, 0 failed.
- `git diff --check`: passed.

## Remaining Gates

This resolves the reproducible Android startup and compact-reader ANRs in the
tested simulator matrix. Tapal remains not production-ready. Required work
still includes:

- Profile and reduce the roughly 18-second existing-mailbox background restore.
- Upgrade or replace SkiaSharp 2.88.9 native assets to satisfy Android 16 KB
  page-size requirements for every packaged ABI.
- Repeat cold-start, warm-start, resume, reader, rotation, split-screen,
  font-scale, TalkBack, keyboard, pointer, memory-pressure, and soak matrices on
  physical phones and tablets.
- Add native automated interaction and startup-performance regression gates.
- Complete native notifications, OAuth callback routing, background policy,
  safe file handoff, accessibility adapters, signing, Play packaging, telemetry
  consent, crash reporting, and rollback certification.

Production status: **blocked by the remaining native, performance, physical-
device, distribution, and certification gates above; no longer blocked by the
reproduced simulator startup or compact-reader ANR.**
