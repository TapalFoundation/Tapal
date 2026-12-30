# Tapal Security Review

Phase 10 introduced the following controls. This document records their design
and historical review, not a current release sign-off. The 2026-09-24 source
audit and final executable acceptance are tracked separately in the goal
checklist.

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
- Crash diagnostics: exported records retain only the fixed product version and
  redacted placeholders; arbitrary exception text, stack frames, caller-provided
  header strings, and metadata are not safe to release by pattern matching.
- Diagnostics bundle: Settings exports a local JSON bundle with hashed
  account/client identifiers, typed health/count/status fields, and redacted
  free-form account, provider, timeline, notification, import, and audit text.
  It omits credentials, identities, aliases, raw MIME, message bodies, and
  caller-provided crash text. Final export inspection remains required.
- Public-source handoff: `scripts/export-public-tree.sh` requires a clean
  committed Git tree and reads its regular-file blob bytes by object identity.
  It rejects symlinks, gitlinks, unsafe path aliases, and partial candidates;
  it verifies the exported files against a SHA-256 manifest and runs the
  committed hygiene and sensitive-content checkers. Final release still needs
  manual content review and an archive or mirror readback bound to that exact
  manifest and commit.
- Encrypted mail: S/MIME and OpenPGP are explicitly unsupported in the current
  alpha. See `docs/release/encrypted-mail.md` for the roadmap and the user-facing
  rule that unsupported encrypted/signed messages must not be silently presented
  as verified, decrypted, indexed, summarized, or agent-readable.

Before beta, each control needs a manual review against real packaged artifacts.
Before 1.0, review must include signed installers, update feeds, attachment open
flows, OAuth refresh, database key rotation, and MCP client revocation.

## Alpha Review Matrix - 2026-06-17

This matrix is a dated historical assessment. Its “Accept for alpha” cells do
not certify the current source: interactive OAuth was subsequently implemented
but is not live-provider certified, and the MCP host-config publication and
rollback path now has a known source-level race/privacy gap. The 2026-09-24
release evaluator intentionally reports security/migration/promotion gates as
unverified even when signing environment variables are present.

| Area | Current assessment | Release decision |
| --- | --- | --- |
| OAuth redirect handling | At this June 17 checkpoint, interactive Gmail and Microsoft OAuth redirects were not implemented. Interactive source was added later, without live-provider certification. | Keep native OAuth unchecked in the production plan. Review redirect origin validation, state/PKCE, localhost binding, scheme registration, error handling, and token exchange before OAuth certification. |
| Token storage | Provider tokens and MCP client hashes go through the platform secure-store abstraction. Desktop services use macOS Keychain, Windows Credential Manager, or Linux Secret Service; development file secrets are not used by production desktop services. The explicit plaintext account-settings backup includes login usernames and addresses but excludes passwords, app passwords, OAuth tokens, and secret names. The redacted diagnostics bundle excludes credential usernames and secret names. | Accept for alpha. Re-review token refresh, revocation, expiry, and key rotation before beta. |
| MCP token policy | MCP clients use scoped policies, one-time plaintext token display, stored hashes, revocation, rate limits, loopback-only HTTP binding, stdio token checks, dry-run config preview, rollback, and audit. Read-only clients are denied mutating tools before side effects, and confirmation-required send paths do not queue mail automatically. | Accept for alpha. Re-run manual client revocation/config install review on packaged artifacts before beta. |
| Path writes | Account backup, diagnostics bundle, and MCP config installers write through known app/config/log paths or exact user-agent config paths surfaced in preview. Public export refuses in-tree and non-empty destinations, and MCP config rollback restores prior contents or deletes files Tapal created. | Accept for alpha. Re-review Windows/Linux path handling and symlink behavior before signed cross-platform installers. |
| Logs and diagnostics | Crash diagnostics sanitize mail content, raw MIME, subjects, addresses, tokens, and local user paths. Diagnostics bundles hash account/client identifiers, redact free-form mail-content fragments, and omit secrets, identities, aliases, raw MIME, and message bodies. | Accept for alpha. Re-review once persistent log sinks or uploaded support bundles exist. |
| Crash reports | `CrashDiagnosticsSanitizer` redacts sensitive metadata and stack text; the current app uses an in-memory crash sink rather than a cloud reporter. | Accept for alpha. Re-review crash persistence/upload controls before beta. |
| Exported public source | The June 17 alpha review relied on local-file exclusions and public-tree scans; it did not establish immutable exported-byte custody. The current exporter uses clean committed blobs and verifies a candidate manifest, while final archive or mirror readback remains open. | Historical alpha assessment only. Public mirroring requires review of the exact committed content, final published-byte inspection, and Public Export CI. |

## Open Security Review Gates

- Native OAuth redirect/token exchange and real-account principal-binding
  certification; interactive source now exists but is not a live sign-off.
- MCP host-config atomic private publication, current-state rollback, and
  packaged client revocation/audit verification.
- Real provider certification with token expiry, revocation, reconnect, and
  throttle behavior.
- Signed/notarized package review and update-feed signature review.
- Secure-store failure review on real macOS and Windows packaged release
  artifacts. Linux Secret Service retains source/development coverage, but a
  future Linux release requires its own packaged secure-store review.
- Symlink/path traversal review for all user-selected export/import locations.
