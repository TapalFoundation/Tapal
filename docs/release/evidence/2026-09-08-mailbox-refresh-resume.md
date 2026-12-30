# Mailbox Refresh Resume Verification

Date: 2026-09-08

Status: desktop refresh fixes verified; production certification remains incomplete

## Source And Environment

- Branch: `chore/dependabot-compatible-updates`.
- Base commit: `a4d5cbfa9675881a3ba49d6eaf3334696a698405`.
- Existing uncommitted changes were preserved. This continuation has not been
  committed or pushed.
- macOS 26.6, .NET SDK 10.0.400/runtime 10.0.11, Xcode 26.6 (17F113).
- The SDK rolls forward from the repository's declared 10.0.300 according to
  its existing `latestFeature` policy. The new SDK has no registered Android
  or iOS workloads; packs belonging to earlier SDKs are not proof of a working
  current mobile toolchain.

## Corrections And Regression Evidence

An account refresh now cancels the preceding selection/search load. The message
list checks cancellation again after its asynchronous reader completes and
before publishing list status. A late reader cannot replace the status or
reader state established by a completed newer refresh.

The earlier account-notification test also observed a changed account property
before the queued native action finished. It now awaits the existing native
action completion API and checks the saved status, account policy, persisted
policy, and cleared busy state. This distinguishes action completion from an
intermediate refresh state.

A deterministic regression pauses one read, completes a newer account refresh,
focuses search, then releases the old read while deliberately ignoring its
cancelled token. With the final cancellation check temporarily removed, this
test failed: `1 search result` replaced `Search focused`. The guard was restored
immediately. Both focused tests pass with the guard present.

The first complete 756-test aggregate passed, but Computer Use then exposed a
second defect: Welcome's sample-mail action stayed at `Preparing mailbox` after
seeding finished. Clearing `Accounts` caused the bound Avalonia list to clear
`SelectedAccount`, which started another load and cancelled the refresh itself.
The old narrow suppression block only covered assigning the final selection.

Account rows are now prepared before publication. Collection replacement and
selection restoration happen together under the selection-load guard, with the
previous account ID retained independently of the bound list. No asynchronous
work runs inside that replacement block. A regression emulates the list's Reset
callback, proves first-click sample loading, and checks that a subsequent refresh
retains a specifically selected sample account. It failed before the correction
and passes afterward. Fresh packaged Computer Use independently confirms the fix.

Local machine-readable results are retained under
`artifacts/verification/2026-09-08/`:

- `mail-refresh-focused.trx`: 2 passed, 0 failed.
- `mail-refresh-negative-control.trx`: one expected failure with the guard
  temporarily removed. This is regression-test evidence, not an accepted
  product failure.
- `release_*.trx`: initial aggregate, 756 passed, zero failed/skipped. This
  predates the bound-selection correction and is not the final source baseline.
- `account-selection-negative-control.trx`: one expected failing regression
  before the selection correction (`Ready` instead of `Sample mailbox ready`).
- `account-selection-focused.trx`: 5 passed, zero failed/skipped, including
  first-run, deferred startup, bound selection, delayed read, and account policy.
- `release-final_*.trx`: final-source aggregate, 757 passed, zero failed/skipped:
  170 unit, 229 integration, 15 architecture, 4 contract, and 339 UI. The UI
  project completed in 21 minutes 32 seconds.

## Verification Boundaries

- Formatting and whitespace checks pass.
- Theme contract passes: 75 brush tokens and 20 contrast pairs.
- Provider matrix schema passes: 12 providers and 9 action groups. Schema
  validity does not establish live-provider certification.
- Human-test evidence schema passes; this does not establish a fresh UI pass.
- Full desktop Release build passes with zero warnings and zero errors. Its log
  is `artifacts/verification/2026-09-08/desktop-release-final-build.log`.
- The final-source full Release test aggregate passes all 757 tests.
- Computer Use initially reported a locked Mac. A later state check succeeded;
  the current package human replay below replaces that temporary blocker.
- Mobile workload installation requires administrator access. The normal
  install reported inadequate permissions and noninteractive sudo reported
  that a password is required. No administrator credentials were requested,
  entered, or stored by the agent.

## Current macOS Human Replay

All interactions used Computer Use against isolated local synthetic state. No
real provider account was connected and no personal messages were inspected or
changed. The corrected app was also launched from its read-only DMG using the
same synthetic profile to test persistence, then closed and the image detached.

| Workflow | Observed result |
| --- | --- |
| Welcome to sample mail | One click reaches five inbox messages, their reader, and `Sample mailbox ready`; the reproduced loading stall no longer occurs |
| Search | Synthetic Vendor query produces one result with the matching reader and a removable search chip |
| Region collapse | Account Rail, Conversation List, Content Workspace, Context Rail, and Status Bar all disappear; only the full-width Global Command Bar remains |
| Hidden-workspace recovery | Restoring Context Rail and opening Settings restores usable Content Workspace; Reset Workspace Layout shows all five regions again |
| Appearance | Dark, High Contrast, and Reduced Motion controls apply visibly; Reset Appearance restores defaults |
| Cleanup | Scan completes with six groups over six local messages; group membership overlaps; a reviewed Mark Read action completes two local-only items with zero provider replay and an Activity record |
| Restart | Mounted-DMG launch retains changed read state (two inbox messages unread) and the completed local-only Cleanup receipt after rescan |
| Keyboard | With a mailbox control focused, Ctrl+K opens Commands; typing and Enter from its search field run Search; Tab exposes list and Run focus; Space activates Run; Escape dismisses the palette |

This is a bounded human smoke pass, not full visual or accessibility
certification. Enter from the focused result list did not execute a command in
this replay, although search-field Enter and the Run button did. Empty command
queries such as `Refresh` leave a Run affordance without explicit no-results
copy. Some selected-message actions remain in the native tree when all regions
are collapsed. These need the broader command/focus/hidden-control review. A
coordinate click on the toolbar was rejected by Computer Use as
`windowNotFoundAtPosition`; that attempt does not establish a product defect or
pointer-resize coverage. No complete VoiceOver or minimum-window matrix is
claimed.

The mounted seeded launch exposes one native window and records 367,179,448
managed bytes and 616,464,384 working-set bytes, below the seeded 512/900 MiB
ceilings. This is a startup sample, not long-soak or all-workspace certification.

Local screenshots under `artifacts/verification/2026-09-08/`:
`sample-mail-stalled.jpg` (before fix), `sample-mail-ready.jpg`,
`all-regions-collapsed.jpg`, `general-dark.jpg`, `general-high-contrast.jpg`,
`cleanup-local-only-receipt.jpg`, `cleanup-activity.jpg`,
`mounted-dmg-restart.jpg`, `keyboard-search-command.jpg`, and
`cleanup-restart.jpg`.

## Desktop Packages

Packaging used a separate MSBuild artifacts directory while the full tests ran,
preserving the test runner's loaded binaries. `NuGetAudit=false` was supplied
for restore/build; no current dependency assessment was performed.

| Artifact | Result | SHA-256 |
| --- | --- | --- |
| macOS app executable | Self-contained ARM64 package; shipping policy, strict local ad-hoc signature, and human replay pass | `71b7c98d50f8853370416df9311116fa977ffb3158feb85f1165a278114089b9` |
| macOS DMG | Created, mounted, structurally verified, launched read-only, and detached successfully | `a62360384a8e44e5883487109e0930ef651aa122360a2509d5be2971dd77664c` |
| Windows x64 executable | Self-contained GUI x86-64 package; shipping policy passes | `ccc818fd2916064b146812dc28d6ced8fe9ba14f6dd40bfabecb6cd99193ac62` |
| Windows ARM64 executable | Self-contained GUI Aarch64 package; shipping policy passes | `9889fefacbff74ddeb0b60919fdd5f70f822a39fe1f4a75bd5172b0bb58f0df3` |
| Windows x64 ZIP | Compressed data integrity passes | `f8143ef355cb9b89c0bbfe33baee67a98082f0eb80dfed821ea46974d468d61e` |
| Windows ARM64 ZIP | Compressed data integrity passes | `0e56b34e4e3bf07167e53a791c5a36c86f78854e9817f9a360ecbd55919f0351` |
| Shared `Tapal.App.dll` in all three packages | Identical UI assembly | `1886708f340de06265a9026323e50c0aa0ecc5a7dccbf69baffa8afae4c1cd90` |
| Avalonia Native in macOS package | Existing patched library retained | `6d5997d379505b4eeced171050eed3185484696ad0b12d95847f094c41206470` |
| Notification bridge in macOS package | Rebuilt and packaged | `9c7d0dbe85f6cb86788b64f7319208345881378c412a26a891f11446c041d348` |

Packages are under `artifacts/alpha/osx-arm64/`, `artifacts/alpha/win-x64/`,
and `artifacts/alpha/win-arm64/`. The prior DiskImages `Device not configured`
failure did not recur. DMG structural verification and mounted runtime/human
replay pass; trusted signing/notarization and Gatekeeper remain open.
The Windows archives are
`artifacts/verification/2026-09-08/tapal-win-x64.zip` and
`artifacts/verification/2026-09-08/tapal-win-arm64.zip`.

The zero-warning desktop build log SHA-256 is
`8961955e08390c1ff6d83572d7303b5d12caf2f4d94ef657c9e60c81412bfee1`.

Source SHA-256:

- `src/Tapal.UI/ViewModels/MainWindowViewModel.cs`:
  `dd52c9625b6f1c799487d9089370c6303872757f05cb4796903f3a29af496588`
- `tests/ui/Tapal.UiTests/MainWindowViewModelTests.cs`:
  `09caa541de7bc6005f806a3292d0932dbcc219cb5379abfa1d911bc08896a4f4`

The initial September 8 package's shared UI hash was `3256a90a...` and its
macOS executable hash was `51479ea3...`. Those packages were rejected by human
testing and rebuilt; the final table above supersedes their earlier hashes.

The August 10 mobile artifacts remain evidence for their recorded recovery
revision and predate this cancellation change. Current mobile packages and
human replay must be recorded before claiming current-source platform parity.

## Remaining Release Work

Broaden command/focus/hidden-control coverage, refresh Windows human replay,
and restore the mobile workload toolchain and
rebuild/replay Android,
iPhone, and iPad artifacts. The canonical plan still requires physical devices,
complete keyboard/VoiceOver/TalkBack and localization coverage, live-provider
action certification, interruption and soak evidence, trusted distribution,
installation/update/rollback checks, independent review, and Git provenance.

The final current security and dependency assessment remains deferred until
every preceding implementation, test, package, human, and fix gate is complete,
as explicitly required by the user.
