# Private Storage Classification

Date: 2026-07-17

Blob-read behavior updated: 2026-09-24 (source reviewed; executable validation pending).

Provider Stop journal classification updated: 2026-09-29 (source reviewed;
export and package validation pending).

## Policy

Tapal classifies local persistence by payload, not by file extension. Mail
content, user-authored text, provider/account identifiers, user-selected local
paths, and provider-operation details require authenticated encryption. Files
that exist only because the user explicitly requested an interoperable export
remain plaintext, but are atomic and owner-only. Bounded operational state may
remain owner-only plaintext only when it contains hashes, aggregate counts,
enums, timestamps, and non-content preferences.

On Unix hosts, private files use `0600` and private directories use `0700`.
Production encryption keys are independent per store and are held by the
platform secret store. The development file-secret fallback is not used by
`DesktopPlatformServices`; it is nevertheless atomic and owner-only.

## Authenticated Encryption

| Payload | Storage | Protection and failure behavior |
| --- | --- | --- |
| Mail database, contacts, calendars, operations, audit | `tapal.db` and sidecars | SQLCipher with an OS-backed key; database directory `0700`, database/WAL/SHM `0600` |
| Provider-content Stop journal and compact retired receipts | `tapal.db`, WAL, SHM, and preserved encrypted database copies | Operation IDs, exact account/incarnation witnesses, fetch tokens, issuer timestamps, per-ticket outcomes, and retired token reservations are private SQLCipher material. Ordinary live-row retirement does not erase records already captured in an encrypted backup or recovery copy |
| Raw MIME and attachment bytes | blob root | New encrypted writes use chunked AES-256-GCM `TAPBLB02`, per-path binding, an authenticated terminal and plaintext SHA-256. Supported legacy plaintext/v1 reads preserve their on-disk bytes; reads do not migrate. Recognized encrypted data requires its existing key and successful authentication |
| Account configuration and embedded identities | `mail-accounts.json` | AES-256-GCM plus existing process/cross-process lock and crash-safe replacement |
| Composer recovery, templates, identities, saved searches | their private JSON documents | Independent AES-256-GCM keys, typed legacy migration, last-issued-write sequencing, atomic write-through replacement, and visible hold without overwrite |
| Mail reminders and user-authored reminder defaults | `mail-reminders.json`, `mail-reminder-preferences.json` | Independent AES-256-GCM keys; save/reset authenticates retained data before mutation |
| Sender preferences | `sender-preferences.json` | Encrypts addresses, notes, vacation subject/body, and interruption policy |
| Cleaning Assistant state | preferences, unsubscribe history, operation batches, scan runs | Independent encrypted documents for group names, addresses, URLs/tokens, message/account/operation IDs, details, and receipts |
| Mail rules | `tapal-mail-rules.json` | Internal rules encrypted; explicit import/export remains reviewed plaintext |
| Contact merge decisions | `contact-merge-resolutions.json` | Encrypts addresses, provider/contact IDs, and notes; account removal authenticates decisions before any revocation or deletion |
| Calendar reminder delivery history | `calendar-reminder-notifications.json` | Encrypts external/event IDs, occurrence timestamps, and delivery keys; corruption is retained and reminders are visibly held |
| Legacy imported local-model references | `local-models.json` | Encrypts user-selected filesystem paths; tamper/missing-key state is held without replacing the registry. Under the current goal these are unresolved migration metadata, not authority to read, hash, census, export, execute, or delete weights; retiring the existing model-file controls remains pending |
| Provider contact-photo metadata | each cached photo `.json` companion | Encrypts account/provider/contact/external IDs and is cryptographically bound to the hashed cache path |
| Local Tasks | dedicated task database and retained legacy document | SQLCipher production database; AES-256-GCM legacy recovery evidence |

Legacy plaintext can remain in the blob root even when encryption is configured. Ordinary reads no longer convert plaintext or v1 blobs. Android still rejects v1; opening a blob on desktop does not convert it. An explicit safe conversion workflow remains pending. The bounded import/rollback verification reader retains its stricter authenticated-format requirement. Store initialization may still initialize keys/schema; only the blob read primitive is nonmutating. Earlier dated mobile evidence describes the prior migration behavior and does not validate this change.

All encrypted private-document writes use write-through temporary files, disk
flush, atomic replacement, owner-only permissions, typed validation, and
zeroing of plaintext/key buffers owned by the persistence primitive.

## Explicit Plaintext

The following are intentionally plaintext because another application or the
user must be able to consume them. They are created only by a direct user
action and use atomic `0600` writes:

- Account-settings backup.
- Mail-rule exchange file.
- Redacted diagnostics bundle.
- Message text, PDF, print-ready PDF, EML, and mailbox MBOX exports.
- Calendar ICS and RSVP reply exports.
- Saved/open-preparation attachment copies.

These files are not automatic backups. Their UI and audit state must continue
to say whether mail/provider state changed and where the local copy was placed.
The account-settings backup contains addresses, login usernames, identities,
aliases, and connection settings, not passwords, OAuth tokens, Stop journal
rows, fetch tokens, or operation receipts. The redacted diagnostics bundle does not
read Stop journal tables; its audit-detail field is redacted before export.
The current in-memory Stop Activity Audit uses an account ID and aggregate
outcome description, never a ticket token or operation ID. That UI log is not
the durable Stop receipt and cannot establish historical effect completion.

## Owner-Only Operational State

These documents contain no bodies, subjects, recipient lists, credentials,
tokens, raw provider IDs, unsubscribe URLs, user paths, or AI prompt content.
They remain bounded owner-only plaintext so startup and notification policy can
operate without multiplying secret-store dependencies:

- Appearance, density, reduced-motion, and high-contrast preferences.
- Mail viewing and notification/focus policy.
- Onboarding completion and boolean privacy choices.
- Account-health, outgoing-attention, priority-person, security-attention,
  cleanup-outcome, import-outcome, and Daily Brief transition state. Entity
  keys in these files are truncated SHA-256 fingerprints.
- Notification receipts containing fingerprints, enums, routes, authorization
  state, timestamps, and fixed reason text.
- Import run type and aggregate result counts.

Malformed operational state may be conservatively rebuilt because it cannot
cause provider mutation; the consequence is limited to duplicate/suppressed UI
attention. Each store remains bounded and writes atomically with `0600` mode.

## Transient Caches And Logs

- Provider contact-photo bytes are an explicit-user-requested, 90-day local
  cache. New account-directory names are hashed, metadata is encrypted, image
  files are atomic `0600`, and account/expiry pruning is supported. The bitmap
  remains plaintext because Avalonia consumes a local image path; it contains
  no mail body or credential and is protected by its `0700` cache ancestry.
- Startup trace directories are `0700` and logs are `0600`. Tracing remains
  opt-in outside explicitly supplied test roots.
- Local mailbox recovery evidence contains only a generated recovery ID,
  timestamp, count, and fixed purpose. Recovery directories are `0700` and the
  evidence file is `0600`; preserved database/blobs remain encrypted.

## Known Boundary

Authenticated encryption does not hide file existence, approximate size,
modification time, or the fact that a bounded feature store exists. Explicit
exports and cached photo pixels are plaintext by product contract. Full proof
of Keychain access, permissions, migration, restart, and tamper recovery in the
exact signed macOS package remains a package/human certification gate; local
source tests do not substitute for that evidence.
