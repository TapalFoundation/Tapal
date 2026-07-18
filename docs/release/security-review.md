# Tapal Security Review

Phase 10 turns the security posture into release gates. The current implementation
has controls for the following areas:

- OAuth storage: provider bearer tokens are consumed through provider gateways
  and must be stored only through the platform secure-store abstraction.
  Production desktop services now fail closed to OS-backed secure storage:
  macOS Keychain, Windows Credential Manager, or Linux Secret Service.
- Database encryption: `TapalStoreOptions.EncryptAtRest` defaults the app path to
  encrypted-at-rest initialization, with keys outside the database. The store now
  refuses to open an encrypted production mailbox if SQLCipher is unavailable.
- Secure-store failure UX: startup turns encrypted-store, SQLCipher, Keychain,
  Credential Manager, and Secret Service failures into a redacted mailbox error
  and status message instead of surfacing raw database paths or OS error
  details.
- HTML rendering sandbox: `SafeHtmlRenderer` strips executable blocks, event
  handlers, and local resource references before display.
- Attachment handling: attachment blobs are stored by content hash and safe file
  names. The high-profile attachment policy blocks executable/package/script
  types, oversized files, and invalid names before open flows can proceed.
- Remote content: the high-profile default blocks HTTP/HTTPS remote resources,
  local file URLs, and data URIs unless a future explicit user policy allows
  them.
- MCP token model: loopback HTTP rejects non-loopback binds, client tokens are
  scoped and revocable, and agent actions are audited.
- Destructive operation policy: send/delete/archive-style actions are denied,
  confirmed, or allowed by explicit user or per-agent policy.
- Crash diagnostics: sanitized crash records redact addresses, tokens, raw MIME,
  message bodies, subjects, and local user paths.
- Diagnostics bundle: Settings exports a redacted local JSON bundle with account
  sync health/timelines, provider error state, sanitized crash context, and agent
  audit summaries. The bundle hashes account/client identifiers, redacts
  subject/body/snippet-style free text, removes emails/tokens/local user paths,
  excludes credential usernames, secret names, identities, aliases, raw MIME,
  and mail content, and redacts free-form agent audit details.
- Public-source handoff: `scripts/export-public-tree.sh` removes local configs,
  generated output, dependency folders, raw mail artifacts, and runs
  `scripts/check-sensitive-content.sh` against the exported tree for obvious
  tokens, private keys, and literal credential assignments.
- Encrypted mail: S/MIME and OpenPGP are explicitly unsupported in the current
  alpha. See `docs/release/encrypted-mail.md` for the roadmap and the user-facing
  rule that unsupported encrypted/signed messages must not be silently presented
  as verified, decrypted, indexed, summarized, or agent-readable.

Before beta, each control needs a manual review against real packaged artifacts.
Before 1.0, review must include signed installers, update feeds, attachment open
flows, OAuth refresh, database key rotation, and MCP client revocation.

## Alpha Review Matrix - 2026-06-17

This matrix records the current alpha review. It is not a sign-off for features
that are still absent, especially native interactive OAuth.

| Area | Current assessment | Release decision |
| --- | --- | --- |
| OAuth redirect handling | Interactive Gmail and Microsoft OAuth redirects are not implemented in the current alpha. No production redirect listener, custom URL scheme, loopback callback, or browser handoff is advertised as complete. | Keep native OAuth unchecked in the production plan. Review redirect origin validation, state/PKCE, localhost binding, scheme registration, error handling, and token exchange before OAuth certification. |
| Token storage | Provider tokens and MCP client hashes go through the platform secure-store abstraction. Desktop services use macOS Keychain, Windows Credential Manager, or Linux Secret Service; development file secrets are not used by production desktop services. Account backup and diagnostics bundle exports exclude passwords, app passwords, OAuth tokens, credential usernames, and secret names. | Accept for alpha. Re-review token refresh, revocation, expiry, and key rotation before beta. |
| MCP token policy | MCP clients use scoped policies, one-time plaintext token display, stored hashes, revocation, rate limits, loopback-only HTTP binding, stdio token checks, dry-run config preview, rollback, and audit. Read-only clients are denied mutating tools before side effects, and confirmation-required send paths do not queue mail automatically. | Accept for alpha. Re-run manual client revocation/config install review on packaged artifacts before beta. |
| Path writes | Account backup, diagnostics bundle, and MCP config installers write through known app/config/log paths or exact user-agent config paths surfaced in preview. Public export refuses in-tree and non-empty destinations, and MCP config rollback restores prior contents or deletes files Tapal created. | Accept for alpha. Re-review Windows/Linux path handling and symlink behavior before signed cross-platform installers. |
| Logs and diagnostics | Crash diagnostics sanitize mail content, raw MIME, subjects, addresses, tokens, and local user paths. Diagnostics bundles hash account/client identifiers, redact free-form mail-content fragments, and omit secrets, identities, aliases, raw MIME, and message bodies. | Accept for alpha. Re-review once persistent log sinks or uploaded support bundles exist. |
| Crash reports | `CrashDiagnosticsSanitizer` redacts sensitive metadata and stack text; the current app uses an in-memory crash sink rather than a cloud reporter. | Accept for alpha. Re-review crash persistence/upload controls before beta. |
| Exported public source | `scripts/export-public-tree.sh` excludes private assistant configs, generated artifacts, personal mail JSON, raw mail files, nested `.git`, dependency folders, and build output. It runs public-tree hygiene and sensitive-content scans on the exported tree. | Accept for alpha. Public mirroring must use the sanitized export and Public Export CI. |

## Open Security Review Gates

- Native OAuth redirect implementation and token exchange review.
- Real provider certification with token expiry, revocation, reconnect, and
  throttle behavior.
- Signed/notarized package review and update-feed signature review.
- Cross-platform secure-store failure review on real macOS, Windows, and Linux
  packaged artifacts.
- Symlink/path traversal review for all user-selected export/import locations.
