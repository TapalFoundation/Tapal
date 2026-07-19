# Android 16 KB Page Compatibility

Date: 2026-07-20

## Scope

This production tranche resolves the Android 16 KB native page-size blocker in
the public App repository. It preserves Tapal's Kanakkupilla-style architecture:
shared data code defines provider-neutral storage behavior, while executable
platform hosts own native provider selection, packaging, and lifecycle setup.

This is a compatibility and platform-boundary tranche. It does not claim that
Tapal is production-ready or that the remaining physical-device, provider,
accessibility, distribution, and iOS trimming gates are complete.

## Previous Failure

The earlier Android package contained native libraries that did not satisfy the
16 KB package and ELF requirements. SkiaSharp 2.88.9 produced .NET Android
`XA0141` warnings, and the bundled SQLite/SQLCipher asset included
`libe_sqlcipher.so` with an incompatible load/RELRO layout.

The earlier package therefore depended on Android's compatibility path. It was
not sufficient to update only the managed package or set one AOT linker flag:
every packaged ABI and every native library had to pass package alignment, ELF
segment alignment, and Android 17 RELRO-boundary validation.

## Implementation

### Native assets

- Upgraded SkiaSharp and its Android native assets to `3.119.4`.
- Replaced the legacy Android `SQLitePCLRaw.bundle_e_sqlcipher` native payload
  with Zetetic's official `sqlcipher-android` `4.17.0` Maven artifact.
- Pinned AndroidX SQLite `2.7.0` explicitly in the Android host.
- Configured Android AOT output with both
  `-z max-page-size=16384` and `-z common-page-size=16384`.
- Added the official SQLCipher BSD 3-Clause license and NOTICE attribution.

### Host-owned SQLite provider

- `Tapal.Data` now references only `Microsoft.Data.Sqlite.Core`; it does not own
  a native SQLite provider package.
- `SqliteRuntime` requires an executable host to configure a provider before
  local storage opens.
- `Tapal.Platform.Android` loads `libsqlcipher.so`, resolves exports, and
  installs `SQLite3Provider_dynamic_cdecl`.
- Desktop and iOS hosts own `SQLitePCLRaw.bundle_e_sqlcipher` and configure it
  during host startup.
- Test and replay-crash hosts own their provider packages and initialize them
  explicitly.

This is the same dependency direction used by Kanakkupilla: shared layers do
not branch on an operating system, and thin hosts own native integration.

### Automated package gate

`scripts/check-android-16kb.sh` validates both APK and AAB artifacts:

- APK zip alignment with `zipalign -c -P 16 4`.
- Every packaged `.so` has ELF `LOAD` alignment of at least `0x4000`.
- Android 17 RELRO boundaries satisfy the 16 KB policy.
- APK and AAB failures identify the exact ABI and native library.

Android CI runs this gate after every Release build. Source-contract tests also
protect the package versions, linker flags, Maven dependency, host ownership,
and workflow command from accidental removal.

## Upstream Optional-Assembly Probe

Android logcat records two non-fatal attempts to resolve
`SQLitePCLRaw.batteries_v2` when the first `SqliteConnection` is created.
This is expected upstream behavior, not a missing Tapal runtime dependency.
`Microsoft.Data.Sqlite.Core` intentionally probes the optional convenience
assembly with `Type.GetType(...)` and continues when it is absent. Tapal has
already installed its Android dynamic provider before that connection opens.

Adding the old bundle merely to silence this optional lookup would restore the
incompatible native SQLCipher payload and overwrite the host-selected provider.
The final package instead contains `SQLitePCLRaw.core`,
`SQLitePCLRaw.provider.dynamic_cdecl`, and `libsqlcipher.so`; it does not contain
the obsolete batteries, `provider.e_sqlcipher`, or `libe_sqlcipher` assets.

## Artifact Verification

Fresh multi-ABI Release artifacts:

| Artifact | ABIs | Native libraries checked | SHA-256 |
| --- | --- | ---: | --- |
| `com.tapal.app-Signed.apk` | `arm64-v8a`, `x86_64` | 348 | `a1fa5dec43d05b1c70cc9dbb9a48e322449c009309a24be619cfb57060e7f42e` |
| `com.tapal.app-Signed.aab` | `arm64-v8a`, `x86_64` | 348 | `03bd46a3a2ddf0bcc2fe7293b4f208aaeb00dd00fdb30c6d9f03b0d18836a9cc` |

Result: 696 native-library validations passed. The exact Android Release build
completed with zero warnings and zero errors.

## True 16 KB Runtime Smoke

Environment:

- Android 17 / API 37 emulator.
- Kernel page size: 16,384 bytes, measured with `getconf PAGE_SIZE`.
- Installed package metadata: `pageSizeCompat=0`.
- ABI: `arm64-v8a`.
- Phone viewport: 1280 x 2856 pixels at density 480.
- Synthetic Sample Mail only; no real mailbox, credential, send, deletion,
  remote unsubscribe, or provider mutation was used.

Accepted runtime results:

- Fresh package installed over the existing package without clearing app data.
- Existing encrypted Sample Mail survived the SQLCipher `4.17.0` upgrade.
- Cold activity launch completed in 2.385 seconds.
- `libsqlcipher.so` loaded successfully.
- Local encrypted storage initialized and the mailbox became interactive.
- No Android page-size compatibility dialog appeared.
- No `FATAL EXCEPTION`, fatal signal, application crash, or ANR appeared in the
  isolated Tapal startup log.
- Compact phone onboarding and mailbox layouts rendered.
- Tablet list/reader layout rendered, and collapsing the Conversation List
  removed it without leaving a remnant rail.

Computer Use was initialized for a final macOS-side inspection, but the Mac was
locked and the plugin could not attach. Native emulator input, package metadata,
logcat, launch timing, and rendered screenshots were used for this pass. This is
recorded as a remaining Computer Use recheck, not represented as a plugin pass.

## Visual Evidence

Phone onboarding:

![Tapal Android onboarding on a 16 KB emulator](images/android-16kb-page-compatibility/onboarding.png)

Phone mailbox after a clean source-only rebuild:

![Tapal Android phone mailbox on a 16 KB emulator](images/android-16kb-page-compatibility/phone-mailbox.png)

Tablet mailbox and reader:

![Tapal Android tablet mailbox on a 16 KB emulator](images/android-16kb-page-compatibility/tablet-mailbox.png)

Tablet with the Conversation List fully collapsed:

![Tapal Android tablet with the conversation list collapsed](images/android-16kb-page-compatibility/tablet-conversation-list-collapsed.png)

## Cross-Project Verification

- Architecture tests: 15 passed.
- Contract tests: 4 passed.
- Integration tests: 223 passed.
- UI tests: 309 passed.
- Unit tests: 144 passed.
- Exact aggregate: 695 passed, 0 failed, 0 skipped.
- Desktop Release build: zero warnings and zero errors.
- Android Release build: zero warnings and zero errors.
- iPhone/iPad simulator incremental Release build: zero warnings and zero
  errors; the source-clean trim/AOT warning baseline remains a separate blocker.
- Live NuGet vulnerability audit: 25 projects passed with no known direct or
  transitive package findings.
- Kanakkupilla-style organization validator: 57 of 57 checks passed.
- Format, readiness-plan, canonical-status, theme, provider-matrix,
  human-smoke-schema, stress/security-schema, sensitive-content, and Android
  script-syntax gates passed.
- iPhone/iPad simulator Release still emits the known trim/AOT warnings; that
  independent blocker is not hidden by this Android result.

## Current Status

The Android 16 KB package-alignment blocker is resolved for the tested Release
APK and AAB, both packaged ABIs, and a true 16 KB Android 17 runtime. It is now
protected by CI and source-contract tests.

Tapal remains not production-ready. Android still requires physical phone and
tablet certification, native OAuth callback routing, production notifications,
background-policy and file-handoff completion, complete TalkBack/input/memory
and soak matrices, trusted signing, Play Console tracks, staged rollout, and
rollback evidence. Existing-mailbox background restoration also remains a
performance target.

## Primary Sources

- [Android: Support 16 KB page sizes](https://developer.android.com/guide/practices/page-sizes)
- [.NET for Android: AndroidMavenLibrary](https://learn.microsoft.com/en-us/dotnet/android/binding-libs/msbuild-reference/build-items#androidmavenlibrary)
- [SQLCipher for Android 4.17.0 release](https://github.com/sqlcipher/sqlcipher-android/releases/tag/v4.17.0)
- [SQLCipher for Android repository](https://github.com/sqlcipher/sqlcipher-android)
- [Microsoft.Data.Sqlite.Core provider probe source](https://github.com/dotnet/efcore/blob/v10.0.0/src/Microsoft.Data.Sqlite.Core/SqliteConnection.cs)
