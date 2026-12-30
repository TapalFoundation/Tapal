# Final Deep Security Review

Date: 2026-08-02

## Scope And Ordering

This review was intentionally performed only after the locally implementable
product work, automated matrix, packaged UI smoke, and human-style UI checks
were complete. It covers the public App repository and its generated local
alpha packages. It is an internal engineering review, not an independent
penetration test or a production-readiness declaration.

No personal mailbox content, real provider credential, or private message body
was used. UI workflows used Tapal's synthetic Sample Mail account.

## Security Findings Closed

### Loopback MCP request hardening

- Bounded request bodies to 1 MiB and JSON nesting to 64 levels.
- Bounded concurrent requests to 16 and rejected excess work with HTTP 429.
- Added a 30-second request deadline.
- Removed unbounded per-request `Task.Run` dispatch.
- Converted malformed JSON, oversized input, and unexpected failures to typed,
  content-free responses.
- Stopped returning raw exception messages to MCP clients.
- Added `Cache-Control: no-store` and `X-Content-Type-Options: nosniff`.
- Retained loopback-host enforcement, bearer authentication, fixed-time token
  comparison, scoped clients, rate limits, audit, and policy gates.

Regression tests cover malformed and oversized input, response headers, and
redaction of a synthetic internal secret marker.

### Path and platform-error redaction

- Consolidated local-file validation in `LocalFileHandoffPolicy`.
- Kept canonical-path, existence, regular-file, symlink, and reparse-point
  checks while removing raw path/parser/OS exception details from user-visible
  failures.
- Removed raw operating-system exception details from external-URI and local
  file handoff results on desktop and Android.
- Added a non-echo regression using a synthetic sensitive marker.

### Android component exposure

- Changed the notification restore receiver to `Exported = false`.
- Retained immutable pending intents, a non-exported read-only FileProvider,
  app-cache-only handoff paths, no write grants, and disabled Android backup.
- Inspected the generated APK manifest. Tapal's publisher, restore receiver,
  and FileProvider are non-exported; only the launcher activity is exported.
  AndroidX's profile-installer receiver remains framework-owned and protected
  by `android.permission.DUMP`.

### Patched Avalonia Native provenance

- Pinned Avalonia 11.3.16 source to
  `31fd3094a3ef1cf64adead9ca049b5eaa065691b`.
- Pinned its Numerge gitlink and checked-out submodule to
  `9738c6121fdd143c78d3e25686a7e4e13c00f586`.
- Made unknown Avalonia versions fail closed unless both commits are supplied
  explicitly.
- Verify the repository HEAD, gitlink, and submodule HEAD before applying local
  patches or compiling the dylib.

## Review Results

### Dependencies and supply chain

- Live NuGet audit: 27 solution projects, zero vulnerability findings.
- Desktop audit helper: 25 projects, zero vulnerability findings.
- All GitHub Actions references in the repository are immutable SHA pins and
  workflows use scoped permissions.
- Gitleaks 8.30.1 scanned 25 Git commits and about 8.18 MB: no leaks.
- Gitleaks scanned the current sanitized export and about 8.43 MB: no leaks.
- Two deterministic scanner false positives are suppressed by exact
  fingerprints only: `Shift+Escape` and the synthetic
  `attachments/disguised` test fixture.
- Public-tree hygiene and sensitive-content checks pass on a fresh export.

### Application security review

- No certificate-validation bypass, dangerous binary deserialization, weak
  application cryptography, or input-built SQL query was found in the reviewed
  source.
- OAuth retains authorization code, PKCE, random state, fixed-time state
  comparison, loopback-only callback binding, bounded callback/token input,
  safe provider errors, and OS-secured token storage.
- Local protected data uses SQLCipher plus AES-GCM authenticated documents,
  random nonces, associated data, native Keychain/Keystore secrets, and secret
  buffer clearing.
- Remote images remain public-HTTPS-only with DNS and connect-time private-IP
  rejection, bounded redirects, no cookies/proxy/automatic decompression,
  byte/pixel/dimension limits, and raster signature validation.
- Attachment handoff remains a two-step user action with revalidation and
  platform-scoped read-only access.

### Automated and package verification

| Gate | Result |
| --- | --- |
| Unit | 170 passed |
| Integration | 223 passed |
| Architecture | 15 passed |
| Contract | 4 passed |
| UI | 313 passed |
| Aggregate | 725 passed, 0 failed, 0 skipped |
| Focused hardening | 37 passed |
| Production-scale security fixture | 1 passed |
| Local Release solution build | Passed, 0 errors |
| iOS clean trim/AOT | Passed, 2 approved upstream `IL2104`, 0 errors |
| Source format and diff hygiene | Passed |

The local all-solution build reported one `NU1900` when NuGet's advisory
endpoint was temporarily unreachable. That warning is not used as audit
evidence; the separate live 27-project audit above completed successfully.
`CI=true` correctly rejected this Mac's Xcode 26.6 because the installed iOS
workload requires Xcode 26.5. CI must retain the compatible pinned Xcode image;
local Release verification used the repository's explicit non-CI compatibility
path.

## Human-Style Package Validation

- Android: exact signed APK cold-launched, exposed five Sample Mail messages,
  and live-filtered `newsletter` to one result through native input. The APK
  and AAB passed 684 total 16 KB native-library checks.
- macOS: exact app and DMG passed structure, shipping policy, strict local
  signature, resource ceilings, one-window accessibility, and 60 workspace
  transitions.
- iPhone: Computer Use opened the exact clean AOT bundle, entered Sample Mail,
  observed five messages, and live-filtered `newsletter` to one result.
- iPadOS: the same exact bundle opened Sample Mail, settled the reader in
  portrait, and rotated to landscape without blank, clipped, or overlapping
  primary content.

Computer Use caught an out-of-date generated `Tapal.Import.Thunderbird` AOT
module after a diagnostic linker-only rerun. That generated package was
rejected. iOS intermediates were cleaned, the app was rebuilt in isolation,
the strict trim and shipping gates passed again, and only that clean bundle was
accepted for final iPhone/iPad UI evidence.

## Final Artifact Hashes

| Artifact | SHA-256 |
| --- | --- |
| macOS alpha DMG | `d9085ff3a69d1b1ac70c022c8495d4cd140d8ff59247dd9ca64f0b4c2a3cfc48` |
| macOS executable | `63b991c7717c713934c34f2e880f3a7b79c3dbbe6b0d97a2ffc2cb6c1a55b94d` |
| Patched Avalonia Native | `ef006e3cfa08c99ce3468b002cadd0d11ae1158ff02593eb95c962b1a397f72a` |
| macOS notification bridge | `9c7d0dbe85f6cb86788b64f7319208345881378c412a26a891f11446c041d348` |
| Android APK | `91fe053d51f71da5e78847cf9ab1b8e79bd9c6897e3c1a0ddef428bfb02fa25c` |
| Android AAB | `c1cc5a01be24b93784e7739c6a4883ade927951cc427d9ab8c072c625cbb998b` |
| iOS simulator executable | `c33ab424fbab5ca31b86de15368114daf34a3fcbb6b4a0ba3ac5feaf3cc7056e` |
| Windows x64 app host | `4cd224b877fb91975dcaeaae3b966f4daf3e6494be13d2b3fdc4149befd12a67` |
| Windows ARM64 app host | `8c65acb868db45f00b99fb1f6838ceed6bd6319286a8c65e06ca8ce534df06cf` |

The clean iOS simulator app is 265,628 KiB.

## Unavailable Or External Gates

- GitHub Dependabot and code-scanning alert APIs returned HTTP 403 because the
  current token lacks `admin:repo_hook`; secret-scanning alert access returned
  HTTP 404. Local audits are green, but those server-side dashboards are not
  claimed as reviewed.
- No local CodeQL CLI analysis was claimed. The repository's SHA-pinned CodeQL
  workflow remains the CI control.
- `SQLitePCLRaw.bundle_e_sqlcipher` 2.1.11 and xUnit v2 are reported as legacy
  or deprecated, but not vulnerable. Major migrations to SQLitePCLRaw 3,
  xUnit v3, Avalonia 12, MCP 2, Skia 4, and newer AndroidX packages require
  separate compatibility work rather than an unreviewed release-hardening
  upgrade.
- Independent security review, live-provider certification, physical-device
  matrices, complete accessibility/localization, trusted signing/notarization
  and store review, clean install/update/rollback, and long interruption/soak
  tests remain external release gates.

Tapal therefore remains an in-progress local alpha. This review closes the
locally discovered security findings; it does not make the product
production-ready by itself.
