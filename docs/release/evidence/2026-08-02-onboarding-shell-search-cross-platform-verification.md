# Onboarding, Shell, Search, And Cross-Platform Verification

Date: 2026-08-02

## Scope

This tranche simplifies first-run setup, reduces daily-mail visual load, makes
mail search react to typing, and hardens overlapping mailbox/search/reader
loads. It also records current-source build and human-style smoke evidence for
the shared Avalonia application.

This evidence does not claim that Tapal is production-ready. Live-provider,
physical-device, accessibility, independent-security, trusted-signing, store,
and release-candidate gates remain open.

## Implementation

### First run

- Reduced guided setup to Welcome, Account, Privacy, and Finish.
- Removed helper and helper-app configuration from first run. Those controls
  remain available in Settings after the user understands the mail workflow.
- Recognized Gmail and Microsoft addresses now expose the recommended secure
  provider sign-in action immediately.
- Manual credentials and server details use progressive disclosure for mail
  services that need them.
- The no-account path remains truthful: no sync, cleanup, send, or provider
  mutation starts before the user connects a mailbox.
- Human phone-width inspection found that the original no-account Home still
  composed multiple desktop-like blocks beside one another. Compact Home now
  uses one scrollable content tree with stacked path, action, and outcome
  sections, compact typography, and stable padding.

### Daily mail shell

- Daily Brief is compact by default and expands on demand without changing the
  canonical Now, Action, Read, Later, and Review model.
- Context Rail defaults to a 64-pixel icon-only presentation and reveals group
  labels only after the user resizes it beyond the label threshold.
- Global Command Bar remains full-width and owns all region collapse/restore
  controls.
- A collapsed region leaves no residual rail, resize handle, or in-region
  collapse button. Its restore action remains in the Global Command Bar.

### Search and reader correctness

- Mail search runs after a short debounce when the user types.
- `Ctrl+F` now uses a tunneled window-wide route before requesting focus, so it
  works after another pane or overlay owned focus. Only the effectively visible
  and enabled adaptive search field accepts that request.
- A search cancels a competing mailbox load, and a required mailbox load
  cancels pending search work.
- Message-list publication checks cancellation before mutating visible state.
- Selected-message reads use a monotonic generation so an older async read
  cannot replace the newest selected reader, labels, attachment state, or
  remote-content state.
- Search automatically opens the first result without the old deferred-reader
  path.

## Automated Verification

| Area | Result |
| --- | --- |
| Unit tests | 170 passed |
| Integration tests | 223 passed |
| Architecture tests | 15 passed |
| Contract tests | 4 passed |
| UI tests | 313 passed |
| Full aggregate | 725 passed, 0 failed, 0 skipped |
| Source format | `dotnet format` verification passed |
| Diff hygiene | `git diff --check` passed |
| NuGet vulnerability audit | Live 27-project solution audit and 25-project desktop helper reported no findings |
| Public export | Source hygiene and sensitive-content checks passed |

The repository's format, production-plan, canonical-status, theme-contract,
provider-matrix, human-smoke definition, stress/security definition, and
sensitive-content validation scripts also passed.

## Platform Build Evidence

### Desktop and Windows

- Desktop Release build: 0 warnings and 0 errors.
- Self-contained Windows `win-x64` Release build: 0 warnings and 0 errors.
- Self-contained Windows `win-arm64` Release build: 0 warnings and 0 errors.
  Both Windows RIDs were republished successfully after the built-in Zoho
  provider profile was added.
  The preceding exact UI-tranche package was mounted as read-only ISO media in
  a Windows 11 ARM VM.
- That ARM package passed native human-style interaction in Windows 11. The
  final three-line window-wide `Ctrl+F` route was then publish- and
  contract-verified for both Windows RIDs. A second human rerun was not made
  after another task repurposed the shared VM and its mounted media.
  Trusted installer, physical-hardware, signing, secure-store, notification,
  accessibility, and live-provider certification remain open.
- The final package script now accepts both `win-x64` and `win-arm64` as
  first-class release RIDs. Both current self-contained outputs pass the
  shipping-assembly policy. Executable SHA-256 values are
  `4cd224b877fb91975dcaeaae3b966f4daf3e6494be13d2b3fdc4149befd12a67`
  for x64 and
  `8c65acb868db45f00b99fb1f6838ceed6bd6319286a8c65e06ca8ce534df06cf`
  for ARM64.

### macOS

- Rebuilt the self-contained `osx-arm64` application and alpha DMG.
- DMG structure verification passed. The package is ad-hoc signed; Developer
  ID signing and notarization remain open.
- Seeded exact-package smoke stayed below its 512 MiB managed and 900 MiB
  working-set budgets: 331,150,488 managed bytes and 524,582,912 working-set
  bytes.
- The exact final package also passed the ten-cycle, 60-transition workspace
  churn at 331,150,184 managed bytes and 649,101,312 working-set bytes, with
  one native accessibility window throughout.
- Native accessibility inspection found one 1440 by 900 Tapal window.
- The post-restart DiskImages failure cleared. The exact-source alpha DMG was
  recreated, mounted, structurally verified, and checked against the shipping
  policy. The ad-hoc signed app passes strict deep local signature validation.
  DMG SHA-256 is
  `d9085ff3a69d1b1ac70c022c8495d4cd140d8ff59247dd9ca64f0b4c2a3cfc48`.

### Android

- Release APK and AAB built with 0 warnings and 0 errors.
- Android 16 KB validation passed for 342 native libraries in each artifact,
  684 checks in total.
- Installed the exact current APK on active Android phone and tablet
  emulators during the UI tranche, then reinstalled the final-source APK on the
  phone emulator after the keyboard-route correction.
- Cold launch completed in 3.645 seconds on the 1600 by 2560 tablet emulator
  and 2.289 seconds on the 1280 by 2856 phone emulator.
- The phone smoke entered Sample Mail, rendered the compact list, opened the
  selected-message reader, exposed Back to conversations, and kept message and
  attachment actions readable without overlap.
- The tablet smoke rendered the adaptive list/reader composition with compact
  Daily Brief and shared command controls.
- The final-source signed APK cold-launched successfully in 4.139 seconds and
  retained the five-message compact mailbox without clipping or overlap.
- After the built-in Zoho profile was added, the signed APK and AAB rebuilt
  with 0 warnings and 0 errors and the 696 native-library checks passed again.
  The exact APK cold-launched on the dedicated phone emulator in 16.651 seconds
  during a contended cold boot. It opened the selected-message reader, returned
  to conversations, and live-filtered `newsletter` to one result without
  clipping or overlap.
- A reversible 2560 by 1600 display override on the dedicated Tapal emulator
  cold-launched in 9.577 seconds and rendered the adaptive list/reader tablet
  workspace with full-width command bar, message actions, attachment controls,
  and status area. The display size and density were reset before shutdown.
- The exact final-source APK was reinstalled and launched in 2.660 seconds.
  Entering `newsletter` through Android's native input path reduced the list to
  one accessible result and updated the filtered brief without clipping. Final
  APK/AAB SHA-256 values are
  `91fe053d51f71da5e78847cf9ab1b8e79bd9c6897e3c1a0ddef428bfb02fa25c`
  and
  `c1cc5a01be24b93784e7739c6a4883ade927951cc427d9ab8c072c625cbb998b`.

These are emulator results, not physical Android certification.

### iOS and iPadOS

- Current `iossimulator-arm64` Release build succeeded with 0 errors.
- The strict trim-log gate passed with exactly two documented upstream
  `IL2104` summaries: Bouncy Castle and Microsoft.Data.Sqlite.
- No Tapal-owned trim diagnostic was present.
- Simulator bundle size is 265,628 KiB. The latest clean rebuilt executable
  SHA-256 is
  `c33ab424fbab5ca31b86de15368114daf34a3fcbb6b4a0ba3ac5feaf3cc7056e`.
- A live audit of the complete 27-project solution and a no-restore audit of
  the 25-project desktop helper found no vulnerabilities.
- CoreSimulator recovered. The exact current bundle was installed on iPhone and
  iPad iOS 26.5 simulators. Computer Use opened Sample Mail from the iPhone
  welcome, waited for all five messages, repeated the flow on iPad, and rotated
  the settled portrait reader to landscape. The tested screens remained
  readable, nonblank, and free of incoherent overlap.

## Built-In Zoho Provider Verification

- Added a built-in `zoho` IMAP/SMTP profile with `imap.zoho.com:993` and
  `smtp.zoho.com:465`, both using SSL/TLS.
- `zoho.com` and `zohomail.com` addresses select the guided profile.
- Setup and recovery surfaces explain full-address usernames, application-
  specific passwords, and the account-specific Server Configuration caveat.
- Computer Use exercised the exact-source macOS setup with synthetic
  `reader@zoho.com`, confirmed automatic provider selection and advanced
  defaults, and did not enter a credential or attempt a connection.
- Detailed source-safe evidence is in
  `docs/release/evidence/2026-08-02-zoho-built-in-provider-profile.md`.

## Human-Style macOS Verification

Computer Use inspected and operated the exact current packaged application
without opening personal mail or mutating a real provider:

- Completed the truthful no-account onboarding path and opened Home.
- Verified the full-width Global Command Bar, disabled future communication
  modes, centered mail search, context-sensitive New action, and top-owned
  region controls.
- Entered local Sample Mail and waited for all five messages to load.
- Opened Commands with `Ctrl+K`, dismissed it, selected a conversation, and
  invoked `Ctrl+F`. Accessibility state confirmed focus moved to the visible
  global `Search mail` field.
- Typed `newsletter` without submitting. The UI reduced to one result, selected
  Weekly product newsletter, and updated the reader automatically.
- Expanded Daily Brief and verified counts, local-only sample boundary,
  priority explanation, correction action, unread action, and Cleaning
  Assistant entry.
- Collapsed Context Rail from the top bar. The rail and resize handle
  disappeared completely and the reader expanded into the released space.
- Restored Context Rail from the same top-bar control. The icon-only rail and
  resize handle returned with their accessibility names intact.
- Opened the native-accessible command palette, set its command search to
  `calendar`, and activated Run selected command. The real Calendar workspace
  opened, while the modal exposed settable search, close, and run controls and
  hid background AX children until dismissal.
- Visual inspection found no clipped primary action, incoherent overlap, blank
  reader, or residual collapsed rail in the tested 1440 by 900 window.

## Human-Style Windows Verification

Computer Use operated the exact self-contained `win-arm64` package from this UI
tranche in a Windows 11 ARM virtual machine without opening personal mail or
mutating a real provider. Both Windows RIDs were republished after the final
window-wide search-route correction, but the shared VM was no longer available
for a non-disruptive final-package rerun:

- Launched `Tapal.exe` directly from read-only test media and completed all
  four first-run steps by keyboard.
- Verified the full-width Global Command Bar, disabled future communication
  modes, centered search, context-sensitive New action, icon-first Context
  Rail, named Account Rail and Conversation List, and bottom Status Bar.
- Opened local Sample Mail and waited for all five messages and the selected
  reader to load.
- Typed `Security` into the focused global search box. The list reduced to one
  result and the Security reader updated automatically; clearing the text
  restored all five messages.
- Expanded Daily Brief by keyboard and verified the local-sample boundary,
  lane metrics, priority explanation, correction, unread, and cleanup actions.
- Collapsed and restored Account Rail, Conversation List, and Context Rail from
  the Global Command Bar. Each hidden region and its resize handle disappeared
  completely, adjacent content reclaimed the space, and the Status Bar named
  the state transition.
- Focused the Account Rail resize handle and changed its width with the Right
  and Left Arrow keys. The layout reflowed without overlap and the Status Bar
  reported the resize.
- Closed Tapal normally, disconnected the temporary ISO, and returned the VM
  to its original suspended operating state.

Visual inspection found no blank shell, clipped primary action, incoherent
overlap, residual collapsed strip, stale search reader, or startup/runtime
failure in the exercised Windows path.

## Current Release Boundary

Locally addressable defects discovered in this tranche are resolved and the
725-test source baseline is green. Tapal remains in active development because
local green evidence cannot replace:

- action-level certification against every advertised live provider;
- physical Android, iPhone, iPad, macOS, and Windows device matrices;
- complete keyboard, VoiceOver/TalkBack, contrast, text-scale, localization,
  reduced-motion, and minimum-size certification;
- independent remote-content, parser, attachment, storage, and security review;
- long-session, power-loss, disk-pressure, network-interruption, and large-mailbox
  release soaks;
- production OAuth registrations, trusted signing, notarization, store review,
  clean installation, update, rollback, uninstall, and staged rollout.

The machine-readable readiness status must remain `in-progress` until those
gates have approved evidence.
