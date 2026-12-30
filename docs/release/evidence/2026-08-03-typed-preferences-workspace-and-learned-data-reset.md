# Typed Preferences, Workspace Layout, and Learned-Data Reset Evidence

Date: 2026-08-03; refreshed 2026-08-10

## Scope

This tranche advances CP-021 without changing mail or provider data:

- adds a shared typed preference contract for default value, scope, commit mode,
  persistence, synchronization, transfer availability, audit policy, platform
  availability, and implemented lifecycle capabilities;
- catalogs thirteen resettable durable preference domains and twenty-three
  durable settings/entity contracts in total;
- persists desktop workspace visibility and pane widths as a device-local,
  owner-only preference;
- restores Account Rail, Conversation List, Content Workspace, Context Rail,
  Status Bar, and three clamped pane widths after restart;
- adds Reset Workspace Layout in General settings and the native macOS action
  tree;
- adds independent reset operations for Daily Brief sender learning, safe and
  blocked sender choices, sender interruption choices, and trusted remote-image
  senders;
- preserves vacation drafts and every unrelated sender preference subdocument
  during each narrow reset.

## Preference contract truth

The catalog uses typed values for device, workspace, account, identity, and
provider scope. Its thirteen resettable entries are all device-local because
that is how their implementations behave today. The complete catalog contains
twenty-three durable settings/entity contracts, including account, rule, saved
search, template, identity, and helper-authorization state. None claims Tapal
cloud synchronization or encrypted device transfer where none exists.

Only Notification settings currently implement the complete preview, apply,
and cancel sequence. Immediate settings and explicit-apply settings declare only
the lifecycle capabilities they actually provide. Platform-specific behavior
and complete apply/cancel parity remain future CP-021 work and are not
represented as complete here.

## Workspace layout behavior

- Defaults are centralized in `ShellLayoutPreferenceService`.
- Widths reject non-finite values and clamp to the same bounds used by the view
  model.
- Pointer and keyboard resize completion persist the resulting widths.
- Desktop collapse/restore actions persist visibility choices; temporary phone
  App Menu and tablet Context Rail state remains adaptive session state.
- Reset shows every region and restores default widths without changing mail,
  navigation state, accounts, drafts, or provider data.
- The settings status explains that layout choices remain on the current device.

## Learned-data boundaries

- Clear Saved Senders removes only local safe/blocked sender choices.
- Clear Sender Interruptions removes only sender-specific Always Alert/Quiet
  choices and leaves app/account notification policy intact.
- Forget Trusted Image Senders returns remote images to ask-first behavior.
- Reset Daily Brief Learning removes only encrypted local sender-to-lane
  corrections and restores automatic local classification.
- Vacation reply drafts survive all four operations.
- No operation moves, deletes, marks, sends, categorizes, or otherwise mutates
  mail at a provider.

## Automated verification

- Focused sender/Daily Brief integration: 2 passed, 0 failed, 0 skipped.
- Focused preference/layout/native UI: 7 passed, 0 failed, 0 skipped.
- Native packaging contract: 10 passed, 0 failed, 0 skipped.
- Full unit: 170 passed, 0 failed, 0 skipped.
- Full integration: 229 passed, 0 failed, 0 skipped.
- Full architecture: 15 passed, 0 failed, 0 skipped.
- Full contract: 4 passed, 0 failed, 0 skipped.
- Full UI: 328 passed, 0 failed, 0 skipped in 28 minutes 44 seconds. The first
  aggregate run exposed one five-second native-action status timeout; its focused
  rerun passed, the assertion was aligned with the established 20-second
  asynchronous-command boundary, and the complete UI project then passed.
- Authoritative aggregate: 746 passed, 0 failed, 0 skipped.
- Full Release solution build: succeeded for desktop, Android, and iOS with 0
  errors. The current aggregate build reported 112 repeated `NU1507`/`NU1900`
  warnings because the host has both nuget.org and Telerik sources and the
  vulnerability feeds were unavailable; no compiler/linker defect was reported.
  The clean iOS evidence run passed its exact linker contract with exactly two
  approved third-party `IL2104` diagnostics.
- Fresh patched Avalonia Native: universal `x86_64 arm64`, strict local
  signature passed, SHA-256
  `a0c6fdfbd0296ba87742d098acdce2c1adb774572c214203b01d4ca13aff725e`.
- Exact `osx-arm64` app: shipping policy and deep strict local signature passed;
  executable SHA-256
  `f5f5a5916a091002afdbb7281abc2e0881c0d4c35dff832b689b8b41ffd91ea7`;
  the embedded Avalonia Native binary is byte-identical to the fresh build.
  The notification bridge SHA-256 is
  `9c7d0dbe85f6cb86788b64f7319208345881378c412a26a891f11446c041d348`.
- Current-source DMG: creation and structural verification passed. SHA-256 is
  `c680ed0a2914bc7fd730d5bcbd66fde354b1c5eef253baf5ee04bed758403963`.
- Android Release: signed APK/AAB shipping policy passed; 342 native libraries
  in each artifact passed the 16 KB ELF/package checks, 684 total. APK SHA-256
  is `214c15597eb64b013734bde862da6bcba9b7bf67f33dc899e3a04a8860a13472`;
  AAB SHA-256 is
  `6f9676872d67ca2243ea7d384f37f84c679864f0d385283921e2f6f2823376d3`.
- iOS simulator Release: a clean AOT rebuild passed the executable trim gate
  with exactly two approved third-party `IL2104` diagnostics and 0 errors;
  shipping policy and iPhone/iPad device-family checks passed. Executable
  SHA-256 is
  `5090daeebf5c848f6bbe9bf6b92a1cb26a16c3aaf1d0d18bb5f63d89a474770d`.
- Windows: self-contained `win-x64` and `win-arm64` GUI publish outputs passed
  shipping policy and PE architecture checks. The x64 and ARM64 executable
  SHA-256 values are `005a9147130cf6b849781c3824b62cf33d7be53cc5c6889be6baa7d7747507fc`
  and `3151dad6e98203193f72d27f90243479f260c35564e5c97195601d3b48956758`;
  both embed Tapal.App.dll SHA-256
  `837b3b0c3abaa285fdde81458d4874aae72a242e4d3b861b6ce89722eb99fad0`.
  The package fallback now selects `Tapal.exe` for Windows RIDs and removes a
  stale nested `publish` directory before shipping-policy validation; focused
  packaging tests cover both regressions.
  They remain unsigned publish directories, not installers or Windows human
  certification.
- Formatting, `git diff --check`, production-plan/status schema, theme contrast,
  provider-matrix schema, and UI-human-evidence schema checks passed after the
  evidence refresh.
- Maintained Avalonia Native patch parse/apply check: passed, 6,854 inserted
  native lines reported by `git apply --numstat`.

NuGet vulnerability-feed lookups were unavailable in the restricted local
network and emitted `NU1900`; no current security scan was run because the user
requires security review only after every implementation, automated, packaging,
and human UI gate is complete.

## Packaged human verification

Computer Use exercised the exact rebuilt macOS package with a fresh isolated
`TAPAL_HOME` and synthetic mail only. No personal mailbox was opened.

- Welcome rendered cleanly and Try Sample Mail loaded five visible messages,
  selected a reader, and reported three unread messages.
- A human first-click pass exposed a deferred-startup race that could show the
  sample account before its messages. `OpenSampleMailboxAsync` now awaits the
  startup foundation and completion boundary; an automated regression covers
  the flow.
- Account Rail, Conversation List, Content Workspace, Context Rail, and Status
  Bar each collapsed independently. With all five collapsed, only the full-width
  Global Command Bar remained and no restore strip or pane remnant was visible.
- A human route pass exposed a blank Settings destination when Content Workspace
  was hidden. Workspace destinations now restore Content Workspace before
  routing, and the packaged app plus an automated regression verify the fix.
- Settings restored from the hidden-workspace state; Reset Workspace Layout
  restored every region and default width without changing mail.
- The command palette opened from the Context Rail, accepted `mail`, and Return
  executed Mail Workspace. The explicit tunneled Ctrl+K handler and XAML command
  binding are covered by automated UI contracts; this Computer Use driver did
  not reliably deliver Control-modified key chords to Avalonia.
- Cleaning Assistant scanned the synthetic mailbox and produced six decision
  groups across ten message memberships, with scoped Mark Read behavior visible.
- Appearance, Viewing, Privacy, Vacation, workspace-layout, contact-merge,
  sender-trust/interruption, trusted-image-sender, Cleanup-learning, and Daily
  Brief reset paths were covered across the current and immediately preceding
  isolated packaged passes.
- A true 16 KB Android 17 phone emulator completed mailbox, App Menu, Cleaning
  Assistant, focused review, Evidence, Approval Checklist, Group Actions,
  Samples, collapse, and return navigation. The first human details expansion
  exposed an AOT `SIGSEGV` during a tall `MaxHeight` tween. Mobile decision-size
  transitions now use zero duration while retaining normal opacity feedback;
  the full replay then passed without fatal signal, fatal exception, ANR, or
  visible clipping.
- A dedicated true 16 KB Android 17 Pixel Tablet emulator at `2560x1600` and
  320 dpi completed the fresh welcome, sample mailbox, no-remnant Conversation
  List collapse/restore, Context Rail, six-decision/ten-membership Cleanup,
  queue-and-review two-pane layout, decision details, approval checklist, group
  actions, samples, and return-to-mail path. The final signed APK stayed alive,
  and the filtered Android runtime/fatal log contained no matching entry.
- Fresh iPhone 17 Pro and iPad Pro 13-inch simulator installs completed the same
  Cleanup path. The iPad retained its queue-and-review two-pane composition with
  details expanded and no clipping. The iOS log contained Apple's forward-
  compatibility warning that `UIScene` lifecycle will become required; it did
  not crash and remains framework/platform hardening work.

Source-safe Android tablet screenshots are retained under
`docs/release/evidence/images/final-platform-2026-08-10/`: fresh welcome,
restored mailbox, expanded Cleanup details, and scrolled group-actions/samples
states. They contain synthetic sample mail only.

## Open certification gates

- Exact current Windows ARM64 human execution now passes the mailbox,
  command-palette focus/Escape, keyboard-first Cleanup, local-only receipt, and
  Activity-audit paths recorded in the consolidated 2026-08-10 platform
  evidence. Trusted installer and physical-hardware certification remain open.
- Repeat Android phone/tablet, iPhone, and iPad validation on physical release
  devices and complete the wider keyboard/TalkBack/VoiceOver matrix. Phone and
  tablet emulator plus iPhone and iPad simulator package-human paths now pass.
- Complete platform-specific CP-021 behavior and complete apply/cancel parity
  where the corresponding interaction model is meaningful.
- Complete live-provider certification, trusted signing/notarization and clean-
  device install/update/rollback/uninstall, localization/Unicode native-speaker
  validation, physical-device/storage/network failure testing, and long soaks.
- Run the final security scan only after all preceding product and human UI work
  is complete.
