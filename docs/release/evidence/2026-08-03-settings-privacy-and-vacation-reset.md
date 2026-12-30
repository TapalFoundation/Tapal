# Settings Privacy And Vacation Reset

Date: 2026-08-03

## Scope

This evidence covers the next CP-021 preference-contract slice: one transactional
Reset Privacy operation and one encrypted Reset Vacation operation. Both are
available as visible Settings controls, generated commands, and native macOS
accessibility actions.

The implementation does not remove accounts, messages, identities, signatures,
templates, sender trust, sender interruption rules, remote-content sender trust,
cleanup decisions, helper access, or provider data.

## Behavior Implemented

- Reset Privacy restores the canonical remote-content, attachment-confirmation,
  local Assistant, private meaning-search, and cloud-assistance choices.
- The view model suppresses intermediate persistence while applying those five
  values, then performs one owner-only atomic onboarding-state write.
- `OnboardingStateStore` serializes mutations so rapid privacy changes cannot
  overlap replacement of the same state file.
- A failed Privacy reset restores the prior visible choices and publishes a
  content-free held audit/status result.
- Reset Vacation changes only the encrypted `VacationReply` subdocument. It
  restores the disabled, draft-only default subject/body and clears its dates.
- Sender trust, sender interruption preferences, and remote-content sender trust
  are proven unchanged by the vacation reset.
- Both operations publish explicit Status Bar text and content-free audit entries.
- Both controls have sequential tab order, exact accessible names/help, and
  native macOS button actions.

## Automated Verification

| Gate | Result |
| --- | --- |
| Privacy/Writing behavior and keyboard UI tests | 5 passed |
| Privacy reset restart proof | Included in the 5 focused UI tests |
| Encrypted vacation reset preservation integration test | 1 passed |
| macOS packaging/native-patch unit tests | 10 passed |
| Full unit suite | 170 passed |
| Full integration suite | 226 passed |
| Full latest UI suite | 318 passed, 0 failed, 0 skipped in 20m15s |
| Fresh pinned Avalonia Native 11.3.16 universal build | Passed for arm64/x86_64 |
| Self-contained `osx-arm64` package with local DMG skip | Passed |
| Shipping assembly policy | Passed |
| Strict deep local signature | Valid on disk and satisfies its designated requirement |
| Android Release APK/AAB | Built; shipping policy and 684 native-library 16 KB checks passed |
| iOS simulator Release | Built; shipping policy passed and `UIDeviceFamily` contains iPhone and iPad |

The environment could not reach NuGet vulnerability metadata and emitted
`NU1900` warnings during builds. Dependency/security scanning remains deferred
to the final end-of-goal security gate by current execution instruction.

## Persistence And Data-Boundary Proof

- Privacy was changed away from every default, reset, disposed, and loaded in a
  fresh view model from the same isolated profile. All canonical defaults were
  restored after restart and cloud assistance remained off.
- Vacation reply was enabled with custom text and dates, then reset. A fresh
  encrypted document contained the disabled draft-only defaults.
- The same encrypted document retained one safe sender, one Always Alert sender,
  and one trusted remote-content sender.
- Audit assertions use fixed action/target text and contain no address, message,
  subject, body, token, or local path.

## Exact Package Evidence

- Executable SHA-256:
  `289ed97f3dd9091bdd117fddc67e5a52ba9ffed7ebaf2445ca8ff6d8e0bc0fe8`
- Managed UI assembly SHA-256:
  `961533e4d67ae5d46bc2ebdd856397277d73793406e42f16cb201d7ebaaa570a`
- Patched Avalonia Native SHA-256:
  `e520c7f51ad69f3e8e48dd8bc2ac0c33d6ad87e4a91f6159722b36ba00a79a12`

The host GUI approval service reported that its current usage limit had been
reached when the exact-package resource smoke was requested. No indirect launch
was attempted. Human packaged Privacy/vacation reset and final resource/AX smoke
therefore remain open until explicit GUI execution approval is available.

## Remaining Boundary

CP-021 remains `Partial`. The production plan still requires a shared typed
preference contract covering scope (`device`, `workspace`, `account`, `identity`,
or `provider`), local/provider synchronization behavior, encrypted export/device
transfer behavior, platform availability, apply/cancel semantics, and restart/
redaction evidence for every remaining durable preference. Full packaged
keyboard/VoiceOver coverage and the independent final security review also
remain end-of-goal gates.
