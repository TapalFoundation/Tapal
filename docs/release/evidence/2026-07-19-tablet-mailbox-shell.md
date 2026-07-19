# Tablet Mailbox Shell

Date: 2026-07-19

> Resolution note (2026-07-20): the Android 16 KB blocker recorded in this
> historical slice is resolved by the CI-enforced APK/AAB work in
> `2026-07-20-android-16kb-page-compatibility.md`. Other remaining gates in this
> report are unchanged unless superseded by later evidence.

## Scope

This slice adds a tablet-native mailbox mode between Tapal's existing compact
phone and resizable desktop layouts. It also repairs iOS Release packaging and
adds native application icons for Android and iOS so both tablet hosts can be
installed and evaluated as real applications.

The organization remains aligned with the Kanakkupilla multi-repository model:
the product root contains independent App, Server, Website, and Tools
repositories under `Repositories`, while all implementation in this slice is
confined to the public App repository. The workspace structure validator passes
57 of 57 checks.

Implemented:

- Three explicit responsive modes: compact phone, tablet, and desktop.
- A full-width tablet Global Command Bar with communication mode, centered
  search, dynamic compose action, and workspace controls.
- A horizontal account switcher instead of the desktop account/sidebar rail.
- A bounded Conversation List beside a fluid Content Workspace in landscape.
- A narrow-tablet reader reflow that keeps long subjects and message actions
  clear in portrait and smaller split-screen widths.
- An on-demand Context Rail that replaces the Conversation List on tablet,
  preserving reader width and providing an unambiguous close/restore path.
- Tablet-specific Daily Brief density and status-surface behavior.
- Responsive state restoration so widening to desktop restores the desktop
  pane model without corrupting tablet state.
- Android adaptive and density-specific launcher icons.
- A universal iOS/iPadOS asset-catalog application icon.
- Debug-only `Avalonia.Diagnostics` references and Release-configured restore
  steps for Android, iOS, desktop, and CodeQL build workflows.
- Regression coverage for tablet structure, responsive view-model state,
  Release restore configuration, and native icon metadata/dimensions.

## Responsive Behavior

| Mode | Selection rule | Primary arrangement |
| --- | --- | --- |
| Phone | Width below 720 or height below 560 | One focused list or reader surface |
| Tablet | Native Android/iOS host, or width from 720 through 1179 | Account switcher plus list and reader; Context Rail replaces list |
| Desktop | Width 1180 and above on desktop hosts | Resizable account, list, reader, and context panes |

The tablet list is capped at 360 device-independent pixels. Below 900 pixels,
reader metadata and actions reflow into three rows rather than compressing the
subject or allowing actions to overlap.

## Automated Verification

- Workspace organization validator: 57 passed, 0 failed.
- Solution restore: passed.
- UI suite: 307 passed in 27 minutes 10 seconds before the final tablet
  close-state and packaging-metadata corrections. Exact-source tablet and
  packaging regressions pass. Two later full reruns each passed 306 of 307 but
  timed out in different pre-existing asynchronous workflows while the shared
  Mac was CPU-saturated. Both timed-out workflows passed repeatedly in
  isolation, including 10- and 14-second idle-host runs after a competing
  Kanakkupilla test process completed. Protected CI remains the authoritative
  exact-source full-suite gate.
- Unit suite: 143 passed.
- Integration suite: 223 passed.
- Architecture suite: 15 passed.
- Contract suite: 4 passed.
- Last clean full branch aggregate: 692 passed, 0 failed, 0 skipped.
- Android Release build: 0 errors and 2 known `XA0141` warnings.
- iOS simulator Release build: 0 errors and 99 trimming/AOT warnings.
- `dotnet format Tapal.slnx --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed.

The first Android Release verification used assets restored under Debug and
therefore exposed `Avalonia.Diagnostics` in the native AOT list. Release restore
configuration was corrected across all shipping workflows. The final Android
graph contains 161 native assemblies rather than 164 and no
`Avalonia.Diagnostics` library or runtime asset.

## Android Tablet Hands-On Smoke

Test environment:

- Pixel Tablet Android 15/API 35 arm64 emulator.
- Portrait and landscape orientations.
- Signed self-contained Android Release APK.
- Computer Use and native Android input paths.
- Synthetic Sample Mail only. No real account, authentication, message send,
  deletion, unsubscribe, or provider mutation was performed.
- The installed API 37 AVD could not be used because its local system image is
  missing `system.img`; API 35 was used for the completed matrix.

Accepted flows:

- Opened the tablet mailbox in portrait and landscape.
- Confirmed Mail mode, centered search, compose, and workspace controls remain
  inside the full-width Global Command Bar.
- Confirmed the horizontal account switcher and mailbox filters are visible
  without exposing the desktop account rail.
- Selected synthetic messages and confirmed the reader updates in place.
- Confirmed a long finance subject reflows without clipping or action overlap.
- Opened the Context Rail and confirmed it replaces the Conversation List.
- Closed the Context Rail and confirmed the Conversation List returns with the
  selected message preserved.
- Confirmed the tablet status strip can be fully removed without leaving a
  residual arrow, divider, or empty bar.

Evidence screenshots:

- Portrait shell after header correction:
  `/private/tmp/tapal-tablet-portrait-header-fixed.png`.
- Portrait long-subject reader:
  `/private/tmp/tapal-tablet-portrait-finance-fixed.png`.
- Landscape long-subject regression:
  `/private/tmp/tapal-tablet-landscape-finance-regression.png`.
- Stable landscape mailbox:
  `/private/tmp/tapal-tablet-stable.png`.
- Selected finance message:
  `/private/tmp/tapal-tablet-finance-selected-2.png`.
- Context Rail open:
  `/private/tmp/tapal-tablet-context-open.png`.
- Conversation List restored:
  `/private/tmp/tapal-tablet-list-restored.png`.
- Status surface fully hidden:
  `/private/tmp/tapal-tablet-status-hidden.png`.

### Android production blocker

The visual and interaction matrix passed, but this exact Release build had an
unacceptable cold-start blocker. Instrumented launches took about 6.9 seconds
before first display, the UI thread remained unavailable, and a focus-event ANR
followed. The subsequent responsive-startup slice stages initialization after
the first render opportunity and defers compact-reader work beyond input events.
Its phone and tablet simulator matrix is ANR-free. See
`2026-07-19-android-responsive-startup.md` for the implementation and evidence.

The two remaining `XA0141` warnings also report that SkiaSharp 2.88.9 native
libraries for arm64 and x64 do not satisfy Android 16's 16 KB page-size
requirement.

## iPad Hands-On Smoke

Test environment:

- Isolated iPad Pro 13-inch (M5) simulator, iOS 26.5.
- Native iOS simulator Release bundle.
- Computer Use for visible, human-style interaction.
- Synthetic Sample Mail only; no personal mailbox content was opened or
  recorded.

The first clean Release launch crashed because stale AOT output tried to load
`Avalonia.DesignerSupport` from an incompatible graph. Investigation also found
that the previous conditional asset metadata did not prevent
`Avalonia.Diagnostics` from entering a Release restore. The fix makes the
package reference Debug-only, restores the Apple host explicitly with
`Configuration=Release`, and verifies that the final bundle contains no
diagnostics payload. A final clean rebuild also rejected the simultaneous
modern `AppIcon` and legacy `XSAppIconAssets` declarations. The legacy key was
removed, leaving one modern icon authority and a clean-build regression guard.

Accepted flows after the repair:

- Fresh-installed and launched the native bundle to onboarding.
- Confirmed the branded SpringBoard Tapal icon.
- Entered `Try Sample Mail` and waited for the sample mailbox to settle.
- Confirmed portrait and landscape list-plus-reader layouts.
- Selected multiple synthetic messages and confirmed reader updates.
- Opened the Context Rail and confirmed it replaces the Conversation List.
- Closed the Context Rail and confirmed list restoration and selection
  preservation.
- Confirmed the hidden status surface leaves no residual control or divider.
- Relaunched the final icon-enabled bundle and repeated onboarding-to-mailbox.

Evidence screenshots:

- Clean onboarding:
  `/private/tmp/tapal-ipad-onboarding-clean.png`.
- Portrait message selection:
  `/private/tmp/tapal-ipad-portrait-selection.png`.
- Portrait Context Rail:
  `/private/tmp/tapal-ipad-portrait-context-rail.png`.
- Portrait list restored:
  `/private/tmp/tapal-ipad-portrait-list-restored.png`.
- Clean landscape mailbox:
  `/private/tmp/tapal-ipad-landscape-clean.png`.
- Branded application icon:
  `/private/tmp/tapal-ipad-app-icon.png`.
- Final fresh launch:
  `/private/tmp/tapal-ipad-final-launch.png`.
- Final settled sample mailbox:
  `/private/tmp/tapal-ipad-final-mailbox-settled.png`.

The final iOS Release bundle contains `AppIcon60x60@2x.png`,
`AppIcon76x76@2x~ipad.png`, and `Assets.car`, and contains no
`Avalonia.Diagnostics` payload.

### iOS production debt

The iOS Release build succeeds, but its 99 linker warnings remain unresolved.
They include `IL2026` warnings around reflection-based `System.Text.Json`,
`IL2045` assembly metadata and OAuth paths, and `IL2104` warnings in
Avalonia DesignerSupport, BouncyCastle, and SQLite dependencies. Source
generation, preservation policy, and dependency-level remediation are required
before store certification.

## Artifact Integrity

Android final Release artifacts:

- Unsigned AAB SHA-256:
  `8e0ec258cb7d9da5dc04bfdc4a43c5a3da3ad8acf472c74c67ca3aff88becac5`.
- Signed APK SHA-256:
  `c7a1cf7cf8aae5f5724bae5cbfd537e25bbc7d7854a1bb04d4e0f5d81af02c7e`.
- Signed AAB SHA-256:
  `b411653ede4da639b69c5300a6abe032c0b9e9ddca94d7cd07fa26685944e43d`.

iOS final simulator Release bundle:

- Executable SHA-256:
  `392564834587f8b5668484fb1780ebabc59268782d4008211e46ab24e9dbc4b8`.
- `Assets.car` SHA-256:
  `faf6f3efeede9daf3140779927d10fb4aff91839834cdb10e65a22d586eae4a0`.

## Remaining Gates

This slice completes the planned tablet mailbox behavior; it does not complete
overall application production readiness. The following gates remain:

- Continue reducing Android existing-mailbox background restoration time; the
  reproduced startup and compact-reader ANRs are fixed in the subsequent
  responsive-startup slice.
- Upgrade or replace SkiaSharp native assets for Android 16 KB page sizes.
- Resolve or explicitly preserve every iOS trim/AOT warning path.
- Repeat the full matrix on physical Android tablets and iPads, including
  rotation, split-screen, keyboard, pointer, memory pressure, and resume.
- Add native automated interaction coverage for account switching, mailbox
  filters, list selection, Context Rail replacement/restoration, search, and
  compose at supported tablet sizes.
- Complete native notifications, OAuth callback routing, background execution,
  safe file handoff, accessibility certification, signing, entitlements, store
  packaging, crash reporting, telemetry consent, and release rollback gates.
- Repair or reinstall the API 37 emulator image before Android 16-targeted
  simulator certification.

Production status: **blocked** by Android 16 KB native compatibility, unresolved
iOS trimming risk, physical-device certification, and the broader native
release gates above. The reproduced Android simulator ANRs are resolved by the
subsequent responsive-startup slice.
