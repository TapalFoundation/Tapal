# iOS Trim And AOT Compatibility

Date: 2026-07-20

## Scope

This production tranche removes Tapal-owned iOS trim-analysis warnings,
hardens source-generated serialization across the application, and proves that
the resulting Release bundle launches and renders on both iPhone and iPad
simulators.

This work does not claim that Tapal is production-ready. Physical-device
certification, trusted distribution signing, App Store validation, complete
VoiceOver and interaction certification, and the remaining production roadmap
are still open gates.

## Previous Failure

The source-clean iOS Release baseline emitted 99 trim/AOT warnings. Ninety-six
were in Tapal-owned reflection and serialization paths. Three aggregate
`IL2104` diagnostics came from Avalonia Designer Support, Bouncy Castle, and
Microsoft.Data.Sqlite.

The first post-refactor runtime smoke also exposed a real packaging defect:
`ModelContextProtocol.Core` required `System.Net.Http.Json`, but the trimmer had
removed that whole framework assembly. The app launched, logged the missing
reference, and exited before rendering.

## Implementation

### Source-generated JSON

- Added source-generation contexts for Domain operation payloads and fallback
  fingerprints.
- Added generated serializers for Data recovery evidence and SQLite arrays.
- Added generated serializers for Gmail, Microsoft Graph, and OAuth payloads,
  checkpoints, queued operations, metadata, and token responses.
- Added a UI serializer context covering encrypted private documents,
  preferences, rules, reminders, notifications, diagnostics, imports, and
  onboarding state.
- Changed the encrypted private JSON store to require `JsonTypeInfo<T>` so new
  callers cannot silently reintroduce reflection serialization.
- Replaced MCP anonymous-object serialization with explicit `JsonNode`
  projections and generated metadata for named AI/domain contracts.

### Startup and build hardening

- Removed the reflection-based Avalonia `ViewLocator`; Tapal already creates
  its root view explicitly.
- Removed runtime mutation of Avalonia data-annotation validation plugins.
- Replaced OAuth assembly-metadata reflection with generated build source.
- Added build-time OAuth value validation. Generated identifiers and tenant
  values must match `^[A-Za-z0-9._-]+$` before entering C# source.
- Removed `IL2026`, `IL2045`, `IL2104`, and `XA0141` from the global warning
  exemptions. Only the repository's existing `NU1900` network-audit exception
  remains.

### iOS linker policy

- Excludes `Avalonia.DesignerSupport` and `Avalonia.Diagnostics` from the
  production linker input. The developer assemblies are not runtime
  dependencies, and the explicit policy prevents another platform's prior
  Release output from changing the iOS package.
- Copies `BouncyCastle.Cryptography` and `Microsoft.Data.Sqlite` intact because
  their upstream reflection patterns cannot be proven safe by the trimmer.
- Roots `System.Net.Http.Json` because `ModelContextProtocol.Core` loads that
  framework dependency at runtime.
- Contract tests reject global trim-warning suppression and lock the exact
  exclusion, preservation, and runtime-root policy.

## Final Build Evidence

The final policy check started from a clean graph and used CI's
warnings-as-errors behavior:

```text
CI=true AVALONIA_TELEMETRY_OPTOUT=1 \
dotnet build src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj \
  --configuration Release \
  --framework net10.0-ios \
  --runtime iossimulator-arm64 \
  --no-restore \
  -p:ValidateXcodeVersion=false
```

`ValidateXcodeVersion=false` was a local-only accommodation for the installed
iOS 26.5 workload and Xcode 26.6 pairing. Hosted Apple CI retains strict Xcode
validation with its restored workload and runner-selected Xcode.

Accepted result:

- Build succeeded in 15 minutes 31 seconds.
- 0 errors.
- 0 Tapal-owned trim/AOT warnings.
- 2 known upstream `IL2104` diagnostics: Bouncy Castle and
  Microsoft.Data.Sqlite.
- Both warned assemblies were emitted with linker action `copy` and were not
  trimmed.
- `Avalonia.DesignerSupport` and `Avalonia.Diagnostics` were absent from the
  final linked assembly set.
- `System.Net.Http.Json` was a linker root and was present in the final bundle
  as managed and AOT data.
- Simulator app bundle size: 265,444 KiB.
- App executable SHA-256:
  `5579a89c57dcdfcdfb6d9135dee8e44c796cab701a76af461f6da1d7a49417af`.
- `System.Net.Http.Json.dll` SHA-256:
  `4dfc934cff6ce72f295d5076b3d5e774cfda7a255254e33c5809002f5465c05a`.

The two remaining diagnostics are not hidden with `NoWarn` or
`SuppressTrimAnalysisWarnings`. The iOS host keeps `IL2104` visible but
non-fatal under CI's warnings-as-errors policy, then an exact build-log gate
requires these two assembly summaries and rejects any additional linker
diagnostic. Runtime metadata is preserved explicitly and the result is tested
as built.

## Runtime Smoke

Environment:

- iOS 26.5 simulator runtime.
- iPhone 17 Pro simulator.
- iPad Pro 13 simulator.
- Release `iossimulator-arm64` bundle.
- No real mailbox, credentials, personal message content, send, deletion,
  unsubscribe, or provider mutation.

Accepted results:

- The corrected bundle installed on both simulators.
- iPhone launch created a key window and remained alive beyond 50 seconds.
- iPad launch remained alive beyond 50 seconds.
- The missing `System.Net.Http.Json` startup message did not recur.
- Both form factors rendered the welcome and onboarding experience.
- iPhone used the compact vertically scrollable composition.
- iPad used the two-column tablet composition rather than stretching the phone
  view across the display.

Computer Use was initialized for mouse-level inspection, but the Mac was
locked and the plugin could not attach. Native simulator installation, process
verification, unified logs, and framebuffer screenshots were used. Onboarding
button interaction remains a Computer Use recheck after desktop unlock and is
not represented here as passed.

## Visual Evidence

iPhone welcome flow:

![Tapal iPhone welcome flow](images/ios-trim-aot-compatibility/iphone-welcome.png)

iPad welcome flow:

![Tapal iPad welcome flow](images/ios-trim-aot-compatibility/ipad-welcome.png)

The smoke also recorded two non-blocking polish findings for the UI backlog:
the primary button focus outline is visually heavy on iPhone, and the iPad
composition leaves more unused lower-page space than the information hierarchy
needs. Neither finding affected startup, readability, clipping, or action
availability.

## Automated Verification

- Architecture tests: 15 passed.
- Contract tests: 4 passed.
- Integration tests: 223 passed.
- UI tests: 309 passed.
- Unit tests: 147 passed.
- Exact full-suite aggregate after the source-generation and runtime-root
  changes, and before the final packaging-only developer-assembly exclusion:
  698 passed, 0 failed, 0 skipped.
- Focused trim compatibility tests after the final linker-policy adjustment:
  3 passed.
- CI-equivalent iOS warnings-as-errors build: passed with 2 exact-allowlisted
  upstream warnings and 0 errors.
- The consolidated release build/test sequence completed its multiplatform
  build and all 698 tests; its only failing gate was a stale documentation
  assertion, which was corrected and then passed in focused verification.
- Focused MCP, OAuth, local-store, native-provider, encrypted-private-store,
  and personal-information tests: 137 passed.
- Kanakkupilla-style organization validator: 57 of 57 checks passed.
- `git diff --check`: passed.

## Current Status

The Tapal-owned iOS trim-warning backlog and the simulator startup blocker are
resolved for the tested Release bundle. The iPhone/iPad host now has an
executable trim policy, contract coverage, a successful source-clean build,
and runtime evidence on both adaptive form factors.

Tapal remains not production-ready. This tranche does not replace physical
iPhone/iPad testing, production OAuth callbacks, notification/background
policy certification, VoiceOver and touch interaction matrices, memory and
soak tests, trusted signing, TestFlight/App Store processing, staged rollout,
or rollback evidence.

## Primary Sources

- [.NET: System.Text.Json source generation](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/source-generation)
- [.NET: Fixing trim warnings](https://learn.microsoft.com/en-sg/dotnet/core/deploying/trimming/fixing-warnings)
- [.NET: Prepare libraries for trimming](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/prepare-libraries-for-trimming)
- [.NET: Trimming incompatibilities](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities)
