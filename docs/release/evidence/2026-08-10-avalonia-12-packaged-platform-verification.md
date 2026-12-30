# Avalonia 12 Packaged Platform Verification

Date: 2026-08-10

Status: local verification passed; production certification remains incomplete

Revision boundary: these artifacts predate the later mailbox-refresh
cancellation change. The resumed verification is recorded in
`2026-09-08-mailbox-refresh-resume.md`; references to current source below mean
the recorded August recovery revision.

## Scope

This record covers the final local verification pass after the Avalonia 12
upgrade and the latest responsive-shell, Cleaning Assistant, packaged-host, and
account-setup recovery fixes. The hashes identify the exact current-source
macOS, Android, iOS/iPadOS, and Windows packages used for the recovery replay.
This is not evidence of trusted distribution, live-provider
certification, physical-device certification, or production readiness.

Only synthetic sample mail was used during the human-style workflows. No real
mailbox content, credentials, or provider mutations were captured in this
evidence.

## Corrections Verified

- Avalonia 12 dispatcher lifecycle handling no longer queues UI work through an
  unavailable application dispatcher in headless and test composition paths.
- Synthetic/local-only Cleaning Assistant decisions finish as
  `CompletedLocalOnly`. They no longer create provider replay work for accounts
  that do not advertise provider replay support.
- Cleaning Assistant loading state returns to Ready after a group action.
- Phone-width Activity now stacks its navigation above the review content,
  removes the desktop splitter, reflows the footer, and presents metrics in a
  stable two-by-two grid. Tablet and desktop layouts retain their wider forms.
- Command and shortcut overlays now cycle keyboard focus inside the open
  surface, and unmodified Escape closes either overlay from the global tunnel
  path even when a child control owns focus.
- Commands now includes `Apply Cleanup Decision`, which invokes the same
  confirmation, protected-mail, audit, local mutation, and provider-capability
  gates as the visible Cleaning Assistant action.
- A stale iOS AOT data/DLL mismatch was reproduced, removed with a clean
  simulator build, and verified by launching the exact rebuilt bundle. The
  failure was an artifact-coherency problem, not an accepted runtime warning.
- Account setup and diagnostics failures now use one typed recovery presenter
  for cancellation, offline, credentials, provider policy, server
  configuration, duplicate account, and unexpected failures. Raw provider
  errors, secrets, and private hosts do not enter visible copy or audit targets;
  retry returns to the originating connection or diagnostics action, while
  Review Setup appears only where useful.

## Automated Baseline

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Unit | 170 | 0 | 0 |
| Integration | 229 | 0 | 0 |
| Architecture | 15 | 0 | 0 |
| Contract | 4 | 0 | 0 |
| UI | 337 | 0 | 0 |
| **Total** | **755** | **0** | **0** |

The complete Release solution build passed with zero errors. The repeated
`NU1900` diagnostics were caused by unavailable NuGet vulnerability metadata in
the offline build environment. They are not treated as a completed dependency
or security audit. A clean `iossimulator-arm64` Release AOT build passed with
exactly two approved third-party `IL2104` diagnostics: BouncyCastle and
Microsoft.Data.Sqlite. The later account-recovery source passes its focused 8/8
matrix, full 337/337 UI suite, formatting and theme contracts, and a complete
desktop/Android/iOS Release solution build with zero errors.

The package and human-style results below remain bound to their recorded hashes.
Every supported target family was republished after the recovery and responsive
onboarding source changes, then replayed from the recorded exact artifact.

The opt-in non-security production-scale integration gate also passed 1/1. It
ingested 250,000 messages across ten folders, indexed a 5,000-message thread,
persisted an 8 MiB attachment, and verified bounded FTS results within the
enforced five-minute ingest and ten-second search budgets. This does not replace
provider-backed 250k/1M or long-duration soak certification.

## Package And Platform Results

### macOS

- Exact package:
  `artifacts/alpha/osx-arm64/Tapal.app`
- Shipping-policy check: passed.
- `codesign --verify --deep --strict`: passed with the local ad-hoc signature.
- Packaged smoke: passed with one CoreGraphics window and one native
  accessibility window.
- Managed memory: 107,798,760 bytes, below the 209,715,200-byte gate.
- Working set: 394,674,176 bytes, below the 629,145,600-byte gate.
- Executable SHA-256:
  `0a6fadc5916854cbcc274d3781a99d0af8bd19daa4e5edeb4816d03b87e86cd4`
- `Tapal.App.dll` SHA-256:
  `e828bb9d5584a2952a664366924f3daf01569758a1f593fd5c11017aae33d8dd`
- Avalonia Native SHA-256:
  `6d5997d379505b4eeced171050eed3185484696ad0b12d95847f094c41206470`
- Notification bridge SHA-256:
  `9c7d0dbe85f6cb86788b64f7319208345881378c412a26a891f11446c041d348`
- Exact-current DMG creation is host-blocked: DiskImages returns
  `hdiutil: create failed - Device not configured`. The `.app` package itself
  remains verified. This blocker must not be represented as a passing DMG gate.

### Android

- Final signed APK:
  `src/Tapal.Platform.Android/bin/Release/net10.0-android/com.tapal.app-Signed.apk`
- Final signed AAB:
  `src/Tapal.Platform.Android/bin/Release/net10.0-android/com.tapal.app-Signed.aab`
- Shipping-policy checks: passed.
- The APK and AAB each passed 344 packaged native-library 16 KB checks, for 688
  checks in total.
- APK SHA-256:
  `89dd8e3cc28a32beb5f835a6f9659a729fb0511d99e3dd33ec3594acafc25597`
- AAB SHA-256:
  `66494a53fd93ea392056976d279e17b139e03cc6899af42af306bf70f08c39f7`
- The exact current APK was installed on dedicated API 37.1 16 KB phone and
  tablet emulators. Both processes remained alive and rendered the responsive
  onboarding shell.
- Human-style touch workflows passed on Android phone and tablet emulators,
  including Welcome, Get Started, synthetic address entry, provider change,
  custom-server setup, invalid incoming port `70000`, redacted recovery, and
  `Review setup`. The phone uses two stacked labelled server fields; the tablet
  retains the aligned three-column server row without clipping the recovery
  card or fixed footer.
  Android was operated with its own touchscreen input through ADB because the
  Computer Use integration could not attach to the emulator window.

### iPhone And iPad

- Exact shared simulator bundle:
  `src/Tapal.Platform.iOS/bin/Release/net10.0-ios/iossimulator-arm64/Tapal.Platform.iOS.app`
- Clean AOT Release build, shipping policy, and iPhone/iPad device-family
  declarations: passed.
- Diagnostic log:
  `artifacts/verification/tapal-ios-final-20260810.log`
- Diagnostic-log SHA-256:
  `88cbd73748fd8200b53a4f19c1336472928f475aa46989799792ae2e6fe1660a`
- Linked `Tapal.App.dll` SHA-256:
  `5c17a69c24bca2be4e17a40248d62e7bfc331acf52209bb9b4ced112a6cd546d`
- Simulator executable SHA-256:
  `c35bcaefea25d43b9eda232e75c3a2b118696ac3a76b2e09960c0784a778e0f1`
- The exact shared bundle was installed on an iOS 26.5 iPhone 17 Pro and iPad
  Pro 13-inch (M5) simulator, launched as `com.tapal.app`, and remained alive.
- Human-style workflows passed on both simulators from Welcome through the same
  synthetic invalid-port recovery and `Review setup` flow used on Android. The
  phone kept its compact stacked server layout and fixed footer; the iPad kept
  the aligned desktop server row. No stale-AOT failure, blank surface, clipped
  recovery card, or overlapping action was observed.

### Windows

- Self-contained `win-x64` and `win-arm64` artifacts pass PE architecture and
  shipping-policy checks.
- Exact current ARM64 recovery archive:
  `artifacts/verification/tapal-win-arm64-recovery-20260810.zip`
- Archive SHA-256:
  `eae6902da074cae74ab724122ae33e1e366a35eea275c645ad96da698ce5114c`
- ARM64 `Tapal.exe` SHA-256:
  `8c65acb868db45f00b99fb1f6838ceed6bd6319286a8c65e06ca8ce534df06cf`
- x64 `Tapal.exe` SHA-256:
  `4cd224b877fb91975dcaeaae3b966f4daf3e6494be13d2b3fdc4149befd12a67`
- Shared `Tapal.App.dll` SHA-256:
  `51b5cf07c7389241767f95c5295663f981ec923118a5cf95f70a23656ee201d8`
- The exact archive and embedded DLL hashes matched after transfer to a Windows
  11 ARM VMware guest. The recovery-tranche package remained responsive and
  passed Welcome, Get Started, synthetic address entry, provider change,
  custom-server setup, invalid incoming port `70000`, redacted recovery, and
  `Review setup`. The desktop server row remained aligned and recovery guidance
  updated after the action. The app then closed normally and the encrypted VM
  completed a clean suspend checkpoint.
- The immediately preceding exact Windows package also passed sample-mail
  startup, the mailbox shell, command-palette focus cycling and Escape, `Apply
  Cleanup Decision`, two-message `Mark Read`, truthful `CompletedLocalOnly`
  receipts with no provider replay, and Commands/Cleaning Assistant Activity
  audit entries.
- VMware pointer-coordinate mapping prevented a reliable mouse-only top-pane
  toggle replay. The same current shell toggle is covered by macOS packaged
  human execution and automated UI tests; full Windows physical-device and
  accessibility certification remains open.

## Human Workflow Evidence

The following packaged workflows were exercised from fresh or isolated
synthetic state:

- Welcome to sample mailbox.
- Mailbox and workspace navigation.
- Cleaning Assistant scan, group detail, `Mark Read`, receipt, and Activity.
- Keyboard-first cleanup execution through Commands, including focus cycling
  and Escape dismissal.
- Synthetic invalid-port account setup, redacted recovery guidance, keyboard
  focus that scrolls the recovery card into view, native accessibility
  comprehension text, and the `Review setup` action.
- Local-only completion with no phantom provider replay.
- Phone Activity responsive layout and tablet two-pane behavior.
- macOS collapse/restore, search, folder filter, compose, Calendar, Contacts,
  Tasks, Files, Assistant, Settings, privacy, About, and command palette.

Screenshots are stored in
`docs/release/evidence/images/final-platform-2026-08-10/`. In particular:

- macOS local-only Cleanup completion: `33-macos-cleanup-local-only-resolved.jpg`
- Android phone final responsive Activity:
  `56-android-phone-activity-responsive-fixed.png`
- Android tablet Activity: `43-android-tablet-cleanup-activity.png`
- iPhone final responsive Activity: `48-ios-iphone-activity-responsive-fixed.jpg`
- iPad final Activity: `53-ios-ipad-cleanup-activity.jpg`
- iPhone exact-current rebuilt mailbox:
  `62-ios-iphone-exact-current-mailbox.png`
- Android phone exact-current mailbox:
  `63-android-phone-exact-current-mailbox.png`
- macOS exact-current account recovery:
  `64-macos-account-setup-recovery.jpg`
- Android phone exact-current account recovery:
  `65-android-phone-account-setup-recovery.png`
- Android tablet exact-current account recovery:
  `66-android-tablet-account-setup-recovery.png`
- iPhone exact-current account recovery:
  `67-ios-iphone-account-setup-recovery.png`
- iPad exact-current account recovery:
  `68-ios-ipad-account-setup-recovery.png`
- Windows ARM64 exact-current account recovery:
  `69-windows-arm64-account-setup-recovery.jpg`
- Windows exact-package mailbox: `57-windows-arm64-mailbox.jpg`
- Windows command-palette focus cycle:
  `58-windows-arm64-command-palette-focus-cycle.jpg`
- Windows Cleaning Assistant: `59-windows-arm64-cleaning-assistant.jpg`
- Windows local-only completion:
  `60-windows-arm64-cleanup-local-only-complete.jpg`
- Windows Activity audit: `61-windows-arm64-activity.jpg`

The focus-cycle screenshot was captured after the overlay focus fix and before
the later Commands cleanup item was added. The exact final archive repeated the
focus/Escape behavior and exposed the new item during the recorded human run;
the other four Windows captures are from that final archive.

## Remaining Release Gates

- Restore the host DiskImages service and create, mount, and verify a DMG from
  the exact current source.
- Complete physical Android, iPhone, iPad, macOS, and Windows device matrices.
- Complete VoiceOver, TalkBack, keyboard, pointer, contrast, reduced-motion,
  zoom/font-scale, localization, and minimum-size certification.
- Complete live-provider action certification, failure/interruption coverage,
  long-duration and high-volume soaks, trusted signing/notarization/store
  review, clean install/update/rollback/uninstall, Git provenance, and
  independent review.
- Run the final current security and dependency assessment only after every
  preceding non-security gate is complete, as explicitly required by the user.

No production-ready claim is permitted while any of these gates remains open.
