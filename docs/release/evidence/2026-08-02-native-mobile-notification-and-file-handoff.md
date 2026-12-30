# Native Mobile Notifications, File Handoff, And Final UI Evidence

Date: 2026-08-02

## Scope And Boundary

This tranche closes locally implementable Android and iOS native-service gaps
for notifications and attachment handoff, fixes mobile lifecycle defects found
during human testing, and records exact Release-package UI evidence. It does
not claim production readiness. Physical-device, trusted signing, store,
live-provider, complete accessibility, and independent release-review gates
remain open.

No personal mailbox content was opened or stored. Every mail workflow used the
local synthetic Sample Mail account and its generated text attachment.

## Implemented

### Android

- Added a native notification channel, permission lifecycle, foreground and
  scheduled delivery, activation routing, cancellation, and boot restoration.
- Persisted reminder metadata with Android `SharedPreferences`; corrected a
  lifecycle defect that discarded the preferences owner before the first
  deferred initialization stage completed.
- Added a non-exported, app-scoped `FileProvider`. Attachments are staged only
  beneath Tapal's cache root and handed to another app through a read-only
  content URI with no write permission.
- Kept the full-width Tasks workspace route on compact layouts so reminder
  activation does not open a clipped desktop inspector.
- Added shared `LocalFileHandoffPolicy` validation and unit coverage for
  allowed roots, traversal, missing files, and supported handoff intents.

### iPhone And iPadOS

- Added native notification authorization, delivery, badge, scheduling,
  cancellation, and activation routing through UserNotifications.
- Added `UIDocumentInteractionController` preview/options handoff for local
  attachments.
- Retained the native handoff controller for the complete interaction and now
  releases it on the next main-loop turn after dismissal. This avoids disposing
  native state from inside its own callback.
- Kept all attachment access behind Tapal's existing explicit two-step
  confirmation policy.

### Shared UI

- Replaced device-specific `this Mac` privacy copy with truthful `this device`
  copy on the shared mobile surface.
- Human Android inspection found that the collapsed Daily Brief still reserved
  six hidden grid gaps. Row spacing is now zero while collapsed and enabled
  only by the expanded state, including compact and tablet spacing contracts.

## Automated Verification

- Release solution build: 0 errors; only the two allowlisted upstream iOS
  `IL2104` summaries for Bouncy Castle and Microsoft.Data.Sqlite.
- Unit tests: 170 total in the current project.
- Integration tests: 223 total in the current project.
- Architecture tests: 15 total in the current project.
- Contract tests: 4 total in the current project.
- UI tests: 313 total in the current project.
- Full aggregate: 725 passed, 0 failed, 0 skipped. A full-suite-only timing
  race in one native-action test was reproduced, corrected to await the
  view model's tracked native-action completion boundary, and the complete
  313-test UI project then passed under the same aggregate load.
- Android package policy: exact signed APK and AAB contain no
  `Avalonia.Diagnostics` assembly.
- Android 16 KB validation: 342 native libraries in the APK and 342 in the AAB,
  684 checks total.
- iOS package policy: recorded below against the final clean app bundle.
- Packaging scripts and CI now reject `Avalonia.Diagnostics` in Android, iOS,
  and desktop shipping outputs. The package rule also runs inside
  `scripts/package-tapal.sh`, not only in CI.

## Android Human-Style Verification

The exact signed Release APK was installed on the dedicated Android 17 16 KB
emulator. Its final-source reinstall launched successfully in 2.660 seconds.

- The compact mailbox rendered five messages without overlap or clipping.
- The collapsed Daily Brief reduced to its header and released the blank space
  to the conversation list.
- Expanding the brief restored the sample boundary, priority explanation,
  Open, Correct priority, Review unread, and Clean actions.
- The previously tested native file chooser granted read access only, opened
  the generated text attachment in a real viewer, and returned to Tapal.
- A scheduled task reminder survived emulator reboot, delivered natively, and
  activated the full-width Tasks workspace.
- The final-source APK retained the five-message compact mailbox. Entering
  `newsletter` through the native Android input path live-filtered the list to
  one result, updated the filtered brief and status bar, and exposed the same
  result through Android's accessibility hierarchy without overlap.

Final artifacts:

- APK SHA-256:
  `91fe053d51f71da5e78847cf9ab1b8e79bd9c6897e3c1a0ddef428bfb02fa25c`
- AAB SHA-256:
  `c1cc5a01be24b93784e7739c6a4883ade927951cc427d9ab8c072c625cbb998b`

## iPhone And iPad Human-Style Verification

Computer Use operated the Release simulator bundle without real accounts:

- iPhone onboarding, Sample Mail, compact conversation list, reader, explicit
  attachment confirmation, native Quick Look preview, dismissal, and return.
- A real iOS notification permission prompt was accepted on the test
  simulator; a foreground Tapal test notification then appeared as a native
  banner and left the app stable after activation.
- iPad portrait and landscape layouts rendered the adaptive account switcher,
  conversation list, reader, command bar, and Context Rail without overlap.
- The final clean package removes Avalonia developer diagnostics. Computer Use
  confirmed the exact binary on iPhone and iPad, including iPad portrait-to-
  landscape rotation after the mailbox and reader settled.
- Before the final security rebuild, the 265,584 KiB simulator bundle was
  installed again on iOS 26.5. Computer Use opened Sample Mail from the iPhone
  welcome, waited for all five conversations, then repeated the flow on iPad
  and rotated the settled reader from portrait to landscape. No blank state,
  clipped primary control, or incoherent overlap was visible.
- The final security rebuild initially exposed an out-of-date generated AOT
  module during Computer Use launch. That package was rejected. After a clean,
  isolated rebuild, the exact accepted bundle stayed alive, opened Sample Mail,
  live-filtered `newsletter`, and passed iPad portrait-to-landscape rotation.

Final clean iOS executable SHA-256:
`c33ab424fbab5ca31b86de15368114daf34a3fcbb6b4a0ba3ac5feaf3cc7056e`

Final clean simulator app size: 265,628 KiB.

## macOS Final Package Verification

- The exact self-contained `osx-arm64` app and alpha DMG rebuilt successfully.
  The DMG mounts, contains `Tapal.app` plus the Applications shortcut, and
  passes the structural verifier. The app passes strict deep local signature
  verification and the shipping-assembly policy. Developer ID signing and
  notarization remain external release gates.
- A strict seeded launch stayed within the enforced budgets at 331,150,488
  managed bytes and 524,582,912 working-set bytes.
- The final ten-cycle Mail/Calendar/Contacts/Tasks/Files/Assistant churn
  completed all 60 transitions at 331,154,360 managed bytes and 521,879,552
  working-set bytes. CoreGraphics exposed one 1440 by 900 window and the native
  accessibility tree exposed exactly one `AXWindow` titled Tapal.
- Computer Use verified region collapse/restore, live search, Cleaning
  Assistant disclosure, and the native-accessible command palette. Setting
  Command search to Calendar and activating Run selected command opened the
  real Calendar workspace.

Final macOS artifacts:

- DMG SHA-256:
  `d9085ff3a69d1b1ac70c022c8495d4cd140d8ff59247dd9ca64f0b4c2a3cfc48`
- Executable SHA-256:
  `63b991c7717c713934c34f2e880f3a7b79c3dbbe6b0d97a2ffc2cb6c1a55b94d`
- Patched Avalonia Native SHA-256:
  `ef006e3cfa08c99ce3468b002cadd0d11ae1158ff02593eb95c962b1a397f72a`
- Native notification bridge SHA-256:
  `9c7d0dbe85f6cb86788b64f7319208345881378c412a26a891f11446c041d348`

## Visual Evidence

- [Android final collapsed brief](images/native-mobile-2026-08-02/13-android-final-current.png)
- [Android final expanded brief](images/native-mobile-2026-08-02/14-android-final-expanded-brief.png)
- [Android native file chooser](images/native-mobile-2026-08-02/07-android-file-chooser.png)
- [Android native file viewer](images/native-mobile-2026-08-02/08-android-file-viewer.png)
- [Android reminder after reboot](images/native-mobile-2026-08-02/09-android-reminder-after-reboot.png)
- [iPhone native attachment preview](images/native-mobile-2026-08-02/10-iphone-final-preview-return.jpg)
- [iPhone notification permission](images/native-mobile-2026-08-02/11-iphone-notification-permission.jpg)
- [iPhone notification delivered](images/native-mobile-2026-08-02/12-iphone-notification-delivered.jpg)
- [iPad portrait mailbox](images/native-mobile-2026-08-02/05-ipad-portrait-mailbox.jpg)
- [iPad landscape mailbox](images/native-mobile-2026-08-02/06-ipad-landscape-mailbox.jpg)
- [Final clean iPhone bundle](images/native-mobile-2026-08-02/15-iphone-final-clean-bundle.jpg)
- [Final clean iPad bundle](images/native-mobile-2026-08-02/16-ipad-final-clean-bundle.jpg)
- [Final clean iPad landscape](images/native-mobile-2026-08-02/17-ipad-final-clean-landscape.jpg)
- [macOS command-palette Calendar route](images/native-mobile-2026-08-02/18-macos-final-calendar-command.jpg)
- [macOS accessible command palette](images/native-mobile-2026-08-02/19-macos-final-accessible-command-palette.jpg)
- [Current Android mailbox](images/native-mobile-2026-08-02/20-android-current-exact.png)
- [Current Android live search](images/native-mobile-2026-08-02/21-android-current-search.png)
- [Current iPhone mailbox](images/native-mobile-2026-08-02/22-ios-current-exact-phone.jpg)
- [Current iPad portrait reader](images/native-mobile-2026-08-02/23-ios-current-exact-ipad-portrait.jpg)
- [Current iPad landscape reader](images/native-mobile-2026-08-02/24-ios-current-exact-ipad-landscape.jpg)
- [Final security Android mailbox](images/native-mobile-2026-08-02/25-android-security-final.png)
- [Final security Android search](images/native-mobile-2026-08-02/26-android-security-final-search.png)
- [Final security iPhone mailbox](images/native-mobile-2026-08-02/27-ios-security-final-phone.jpg)
- [Final security iPhone search](images/native-mobile-2026-08-02/28-ios-security-final-search.jpg)
- [Final security iPad portrait](images/native-mobile-2026-08-02/29-ipad-security-final-portrait.jpg)
- [Final security iPad landscape](images/native-mobile-2026-08-02/30-ipad-security-final-landscape.jpg)

The final internal security review is recorded in
`docs/release/evidence/2026-08-02-final-deep-security-review.md`.

## Remaining Release Gates

- Repeat notification, reboot, file-preview, rotation, background, memory, and
  interruption matrices on supported physical Android, iPhone, and iPad
  hardware.
- Complete TalkBack, VoiceOver, keyboard/pointer, text-scale, contrast,
  localization, reduced-motion, and minimum-size certification.
- Complete live action-level provider certification and production OAuth
  registrations.
- Complete trusted signing, provisioning, notarization/store review, clean
  install, upgrade, rollback, uninstall, staged rollout, and support drills.
- Complete independent parser, attachment, remote-content, privacy, and
  security review after all implementation and non-security validation work.
