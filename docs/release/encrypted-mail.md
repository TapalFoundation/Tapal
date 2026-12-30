# Encrypted Mail Support Roadmap (v1 Explicit Provider Fallback)

Status: **Unsupported for local crypto in Tapal v1 — Explicit Provider Fallback Active (`L1562–L1563`)**.

Tapal v1 does not locally decrypt, verify signatures for, sign, or encrypt S/MIME or
OpenPGP messages. Encrypted or signed messages continue to sync and import as mail
items, and Tapal v1 preserves their cryptographic MIME payloads untouched as opaque
content while directing users to their provider web client or system S/MIME/PGP mail
client as an explicit provider fallback until dedicated cryptographic support ships.

## Current Alpha Behavior

- Do not claim S/MIME or PGP support in release notes, app copy, provider
  certification, or support responses.
- Do not auto-decrypt encrypted message bodies or attachments.
- Do not auto-import private keys, certificates, or trust stores.
- Do not sign outgoing messages or encrypt outgoing drafts.
- Do not send automated agent replies that pretend cryptographic verification
  happened.
- Preserve raw MIME where available so future encrypted-mail support can be
  added without losing the original payload.

## User-Facing Rule

If a message is encrypted, signed, or contains a cryptographic attachment that
Tapal cannot safely interpret, the production UI must say that encrypted-mail
handling is unsupported and direct the user to a currently supported mail client
for decryption, signature verification, key management, or encrypted replies.

## Roadmap

1. MIME detection
   - Detect `application/pkcs7-mime`, `application/pkcs7-signature`,
     `multipart/signed`, `multipart/encrypted`, `application/pgp-encrypted`,
     `application/pgp-signature`, and related attachment names.
   - Surface a non-alarming unsupported/encrypted state in the message header.

2. Safe rendering
   - Keep opaque encrypted bodies out of message previews, AI summaries, search
     indexes, diagnostics bundles, and MCP `mail_read` output unless the user has
     explicitly decrypted the content locally.
   - Preserve raw MIME for future local verification/decryption.

3. Key and certificate storage
   - Store private keys, certificates, and trust decisions only through
     OS-backed secure storage or a reviewed encrypted local keystore.
   - Add import, export, backup, rotation, revocation, and recovery UX.

4. Verification
   - Verify signed messages locally.
   - Show signer identity, trust chain, digest algorithm, timestamp, and failure
     reason without hiding unsigned or failed-signature content.

5. Decryption
   - Decrypt locally after explicit user consent and key unlock.
   - Keep decrypted bodies out of crash diagnostics, public exports, logs, and
     agent responses unless a policy explicitly permits that data path.

6. Sending
   - Add explicit sign/encrypt controls per identity and recipient set.
   - Block send when required keys or certificates are missing.
   - Add draft, queued-send, retry, and provider replay tests for signed and
     encrypted messages.

7. Agent policy
   - Extend MCP policy so agents can see only the encrypted/verified status by
     default.
   - Require a separate explicit grant before decrypted content is exposed to
     local agents.

## Release Gate

Tapal can claim encrypted-mail support only after:

- S/MIME and OpenPGP detection tests pass.
- Local key/certificate storage has a completed security review.
- Decrypted content is excluded from crash diagnostics, diagnostics bundles,
  public exports, logs, search indexes, and AI workflows unless explicitly
  permitted.
- Real signed and encrypted messages pass read, reply, forward, draft, send,
  archive/delete, search, MCP, backup, and recovery tests.
