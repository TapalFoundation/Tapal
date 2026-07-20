# Public Readiness Status

**Status:** active development; not production-ready

This is the public, source-safe readiness summary for the open App repository.
Detailed product planning, private provider registrations, signing operations,
mail-derived evidence, and deployment runbooks are maintained outside this
public repository.

## Platform Matrix

| Platform | Host state | Production certification |
| --- | --- | --- |
| macOS | Desktop host builds; local alpha packaging and UI smoke foundations exist | Blocked on trusted signing/notarization, clean-device install/update/rollback, full VoiceOver, and live-provider certification |
| Windows | Desktop host builds from shared UI | Blocked on native human QA, installer/signing, notification/secure-store review, and provider certification |
| Linux | Desktop host builds from shared UI | Blocked on distro packaging, secret-service matrix, human QA, and provider certification |
| Android | Release host builds, uses Keystore-backed private storage, and has adaptive phone/tablet shells; APK/AAB 16 KB compatibility is CI-enforced | Blocked on OAuth callback routing, production notifications/background/file handoff, complete accessibility and real-device matrices, signing, and Play review |
| iPhone | Source-clean Release host builds, links, AOT-compiles, launches, and renders the compact welcome flow in an iOS 26.5 simulator | Blocked on physical-device testing, complete native services and interaction/accessibility certification, signing/provisioning, and App Store review |
| iPadOS | The shared iOS Release host launches and renders its two-column tablet welcome flow in an iOS 26.5 simulator | Blocked on the same native gates plus tablet multitasking, pointer/keyboard, split-view, rotation, and large-layout certification |

## Green Automated Baseline

- Domain/Application/Infrastructure/UI/host architecture tests.
- Desktop, Android, iOS, and iPad-target solution compilation.
- Unit, integration, contract, and UI test projects.
- Public-tree and sensitive-content scans.
- Theme-token, provider-matrix, script-syntax, and source-format checks.
- Local store, provider replay, MCP policy, cleanup, and scale-focused fixtures.

An automated pass proves only the source baseline. It is not a production claim.

## Open Release Gates

- Keep the source-generated iOS trim/AOT contract and explicit preservation
  policy green; track the two preserved upstream `IL2104` diagnostics and
  certify the resulting bundle on physical iPhone/iPad hardware.
- Keep Android APK/AAB 16 KB package, ELF, and RELRO validation green for every
  packaged ABI and dependency update.
- Implement and certify native mobile secure storage, OAuth handoff,
  notifications, lifecycle, file access, deep links, and accessibility.
- Complete adaptive phone/tablet layouts and real-device human workflows.
- Complete action-level provider certification for every advertised provider.
- Complete 100k, 250k, and 1M mailbox performance, interruption, and soak gates.
- Complete screen-reader, keyboard, contrast, reduced-motion, zoom/font-scale,
  localization, and minimum-size certification.
- Complete trusted signing, notarization/store submission, clean installation,
  auto-update/rollback, uninstall, support, privacy, and legal gates.

The machine-readable companion is
`docs/production-readiness-status.json`. It must remain `in-progress` until all
required human, provider, security, distribution, and platform gates have
approved evidence.
