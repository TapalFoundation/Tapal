# Zoho Built-In Provider Profile Verification

Date: 2026-08-02

## Scope

This tranche closes the local product gap between Tapal's advertised provider
families and its guided account setup by adding a built-in Zoho Mail profile.
It does not claim live-provider certification. No personal mailbox was opened,
no credential was entered, and no provider state was changed.

## Official Configuration Basis

The profile follows Zoho's current public guidance:

- [IMAP and SMTP configuration](https://www.zoho.com/mail/help/imap-access.html?src=mail-contact)
- [Application-specific passwords](https://help.zoho.com/portal/en/kb/accounts/manage-your-zoho-account/articles/mfa-application-specific-passwords)

Tapal's built-in defaults are:

| Service | Default endpoint | Transport |
| --- | --- | --- |
| IMAP | `imap.zoho.com:993` | SSL/TLS |
| SMTP | `smtp.zoho.com:465` | SSL/TLS |

The UI states that Zoho's account-specific Server Configuration is
authoritative. Regional, organization-managed, or datacenter-specific accounts
can use the advanced Other mail host path instead of being forced onto the
defaults. Accounts using MFA, federated sign-in, or an organization policy are
directed to a Zoho application-specific password and the full email address as
the username.

## Implementation Coverage

- `ImapSmtpAccountSettings` owns the built-in endpoint, transport, and
  authentication profile.
- `ProviderProfileResolver` recognizes `zoho.com` and `zohomail.com` addresses.
- `ProviderCapabilityMatrix` exposes the same provider-limited truth used by
  the UI and MCP account surface.
- First-run provider cards, automatic address detection, support copy,
  recovery guidance, manual setup, welcome content, and account workspace all
  expose the Zoho path.
- The architecture and provider-action certification documents now describe
  Zoho as a built-in guided profile while preserving the live-certification
  limitation.

## Automated Verification

The final source baseline passed:

| Suite | Result |
| --- | --- |
| Unit | 170 passed |
| Integration | 223 passed |
| Architecture | 15 passed |
| Contract | 4 passed |
| UI | 313 passed |
| Aggregate | 725 passed, 0 failed, 0 skipped |

Provider-focused tests cover the exact default endpoints, TLS modes,
authentication choices, resolver domains, capability matrix entry, setup
notes, app-password recovery guidance, workspace selection, and the native
`setup-provider:zoho` first-run action.

Additional local security and publication checks passed:

- 37 focused `HighProfileSecurityTests` and `ReleaseHardeningTests`.
- The live 27-project solution audit and no-restore 25-project desktop audit
  reported no known vulnerable package.
- Sensitive-content scanning passed on the worktree.
- A fresh public source export passed both tree-hygiene and sensitive-content
  checks.

The final production-scale security fixture passed outside the sandbox. The
focused hardening suite also passed 37 tests. Full details and the accepted
package hashes are recorded in
`docs/release/evidence/2026-08-02-final-deep-security-review.md`.

## Platform Build Verification

- Windows `win-x64` and `win-arm64` self-contained Release publishes completed
  successfully from the final source.
- Android Release APK and AAB completed with 0 warnings and 0 errors. The
  repository's 16 KB verifier passed 342 native libraries in each artifact,
  684 checks total.
- The exact Android APK cold-launched on the dedicated phone emulator, opened a
  message, returned to conversations, and live-filtered to the newsletter
  result. A reversible 2560 by 1600 tablet geometry rendered the adaptive
  list/reader workspace and attachment controls. No clipping or incoherent
  overlap was visible in either screenshot pass.
- The current `iossimulator-arm64` Release bundle completed with 0 errors. The
  strict trim gate accepted exactly the two documented upstream `IL2104`
  summaries and no Tapal-owned trim diagnostic. Bundle size is 265,628 KiB;
  executable SHA-256 is
  `c33ab424fbab5ca31b86de15368114daf34a3fcbb6b4a0ba3ac5feaf3cc7056e`.
- The self-contained macOS app and alpha DMG rebuilt successfully. The DMG
  mounts and passes structural, shipping-assembly, and strict local-signature
  verification. CoreSimulator also recovered, and the exact current iOS bundle
  passed iPhone and iPad Computer Use replay.

## Human-Style UI Evidence

Before the host restart, Computer Use operated the exact-source macOS package
at 1440 by 900:

- It completed the Welcome flow without exposing engineering configuration.
- Entering synthetic `reader@zoho.com` selected Zoho automatically.
- The setup view showed the built-in Zoho choice, exact default endpoints,
  full-address username guidance, application-specific password recovery, and
  the account-specific Server Configuration caveat.
- Changing mail service returned to the provider chooser with Zoho selected and
  exposed the advanced provider details without entering a secret or attempting
  a connection.

After the restart, the exact Android APK was exercised through native Android
input, accessibility hierarchy, and framebuffer screenshots. Computer Use also
operated the exact current macOS, iPhone, and iPad packages. These simulator
results do not replace TalkBack, VoiceOver, or physical-device certification.

## Remaining Gates

- Approved live Zoho account connection, sync, send, mutation, reconnect,
  revoke/remove, app-password lifecycle, and regional-server evidence.
- Physical Android phone/tablet and iPhone/iPad certification.
- Trusted macOS signing, notarization, clean-install, update, rollback, and
  uninstall evidence.
- Complete accessibility, localization, independent-security, performance,
  and long-run release gates.

Zoho remains correctly classified as **Provider-Limited** until those external
and live-provider gates have approved evidence.
