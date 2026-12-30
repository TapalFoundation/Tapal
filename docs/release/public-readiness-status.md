# Public Readiness Status

**Status:** active development; not production-ready

**Current-source validation is pending.** The platform and test results below
describe dated earlier checkpoints. Source changes made after those checkpoints
have not yet completed the final desktop, Android, and iOS validation phase; do
not treat historical passes as evidence for the current working tree.

This is a dated public projection of Tapal release metadata, last reconciled
2026-09-29. The only current task and completion authority is the private
`Requirements/Execution/tapal-ongoing-goal-checklist.md` in the Tapal
organization workspace; this public summary does not create a second task
register.

This is the public, source-safe readiness summary for the open App repository.
Detailed product planning, private provider registrations, signing operations,
mail-derived evidence, and deployment runbooks are maintained outside this
public repository.

At the September 8 checkpoint, the desktop solution built with zero warnings
and errors. Refreshed macOS app/DMG and Windows x64/ARM64 packages passed structural
and shipping checks; the prior DMG creation failure is resolved. The shared
mailbox-refresh fix has a deterministic passing regression with a failing
negative control. Computer Use then exposed and verified a fix for bound account
selection resetting during refresh. That checkpoint passed 757 tests. Its
macOS human replay passed sample mail, search, complete region collapse,
Settings recovery, appearance changes, local-only Cleanup/Activity, keyboard
command execution, and read-only DMG restart persistence. Full command/focus
and accessibility review remains incomplete. No current-source mobile build or
runtime outcome is claimed here.
Historical August results remain bound to those earlier artifacts.

## Platform Matrix

The current production release scope is macOS, Windows, Android phone/tablet,
iPhone, and iPad. The Linux desktop host and local publish output remain
available for development and a future separately approved release; they are
not part of the current production certification or distribution train.

| Platform | Host state | Production certification |
| --- | --- | --- |
| macOS | September 8 app passes shipping and strict local ad-hoc signature checks; its DMG creates, mounts, and passes structural verification plus read-only runtime replay. Computer Use verifies first-click sample mail, search, five-region collapse, Settings recovery, appearance, local-only Cleanup, Activity, keyboard command execution, and restart persistence; seeded startup stays below the resource ceiling with one native window | Blocked on Developer ID signing/notarization, Gatekeeper and clean-device install/update/rollback, broader command/focus/hidden-control and full VoiceOver/state certification, independent review, and live-provider certification |
| Windows | September 8 self-contained `win-x64` and `win-arm64` hosts package from the same shared UI assembly, have the correct PE architectures, and pass shipping policy. The August ARM64 package passed Windows 11 human execution for mailbox, command-palette, Cleanup, local-only receipts, and Activity; current package human replay remains open | Blocked on current package human replay, trusted installer/signing, clean-device and physical-hardware certification, notification/secure-store review, full accessibility, and provider certification |
| Linux (development only) | Desktop host shares the UI and retains local publish paths; this is not a current release package | Outside the current production train. A future Linux release would require distro packaging, secret-service, human/accessibility, provider, and distribution certification |
| Android | At the August 10 checkpoint, the Release host built with Keystore-backed private storage, native notifications, read-only FileProvider handoff, and adaptive phone/tablet shells. The locally signed test APK passed mailbox, Context Rail, six-decision Cleanup, local-only receipts, responsive Activity, and return navigation on true 16 KB Android 17 phone and Pixel Tablet emulators. That APK/AAB passed all 688 packaged native-library 16 KB checks | Blocked on OAuth callback routing, complete background/notification/file-handoff interruption breadth, TalkBack and physical-device matrices, trusted signing, and Play review |
| iPhone | At the August 10 checkpoint, a clean Release host build linked and AOT-compiled with the exact trim contract; the reinstalled checkpoint bundle passed Computer Use welcome, sample mailbox, complete Cleanup review, local-only receipts, and corrected compact Activity on a fresh iPhone simulator, with native notification and document handoff foundations present | Blocked on physical-device and background/lifecycle breadth, complete VoiceOver/interaction certification, signing/provisioning, and App Store review |
| iPadOS | At the August 10 checkpoint, the same clean shared iOS bundle passed Computer Use welcome, sample mailbox, adaptive queue-and-review Cleanup, local-only receipts, Activity, and return navigation on a fresh iPad simulator | Blocked on physical-device, tablet multitasking, pointer/keyboard, split-view, complete VoiceOver/interaction certification, signing/provisioning, and App Store review |

## Historical Automated Baseline

- Domain/Application/Infrastructure/UI/host architecture tests.
- September 8 desktop solution compilation; earlier Android and iOS/iPad builds.
- Unit, integration, contract, and UI test projects.
- September 8 aggregate: 757 passed, 0 failed, 0 skipped (170 unit,
  229 integration, 15 architecture, 4 contract, and 339 UI). Five focused
  regressions and failing-before/passing-after evidence cover both refresh fixes.
- Historical public-tree and sensitive-content scans; the current final security
  pass remains deliberately deferred until every preceding release gate closes.
- Theme-token, provider-matrix, script-syntax, and source-format checks.
- APK/AAB 16 KB compatibility is CI-enforced for packaged native libraries.
- Local store, provider replay, MCP policy, cleanup, and scale-focused fixtures.
- Historical 2026-08-02 internal deep-security review, live 27-project dependency audit,
  repository-history and current-export secret scans, and focused hardening and
  production-scale security fixtures.

An automated pass proves only the source baseline. It is not a production claim.

The latest dated public desktop/package checkpoint linked here is
`docs/release/evidence/2026-09-08-mailbox-refresh-resume.md`. Historical platform
and human-test evidence remains in
`docs/release/evidence/2026-08-10-avalonia-12-packaged-platform-verification.md`.

## Open Release Gates

- Keep the source-generated iOS trim/AOT contract and explicit preservation
  policy green; track the two preserved upstream `IL2104` diagnostics and
  certify the resulting bundle on physical iPhone/iPad hardware.
- Keep Android APK/AAB 16 KB package, ELF, and RELRO validation green for every
  packaged ABI and dependency update.
- Complete and certify the remaining native mobile OAuth handoff, background
  lifecycle, deep-link, physical notification/file-access, and accessibility
  breadth while keeping the implemented secure storage, notifications, and
  file handoff green.
- Repeat the passing adaptive phone/tablet emulator workflows on physical release
  devices.
- Complete action-level provider certification for every advertised provider.
- Complete 100k, 250k, and 1M mailbox performance, interruption, and soak gates.
- Complete screen-reader, keyboard, contrast, reduced-motion, zoom/font-scale,
  localization, and minimum-size certification.
- Complete an independent security assessment and review the GitHub-hosted
  Dependabot, code-scanning, and secret-scanning alerts with an appropriately
  authorized maintainer account.
- Complete trusted signing, notarization/store submission, clean installation,
  auto-update/rollback, uninstall, support, privacy, and legal gates.

The machine-readable companion is
`docs/production-readiness-status.json`. It must remain `in-progress` until all
required human, provider, security, distribution, and platform gates have
approved evidence.
