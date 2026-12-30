# Apple Mail Migration

Status: source-backed first-pass local migration; final native/import proof is
pending. Tapal exposes Apple Mail migration in Settings > Support > Import Mail
through `Import Apple Mail`.

Tapal imports Apple Mail as a local migration source, not as a runtime
dependency.

## Source

Apple Mail stores local mail under `~/Library/Mail/V*`. Tapal's Apple Mail
import path detects the versioned layout, scans `.emlx` messages, parses headers
and body content, preserves normalized raw MIME and decoded attachments, and
writes imported messages through the same local store used by the desktop UI and
MCP tools.

Tapal also reads Apple Mail `MailData/SyncedRules.plist` files. XML plists are
parsed directly; binary plists are converted with macOS `plutil` when available.
Supported single-condition rules are imported into Tapal's local Rules system.
Unsupported multi-condition or unknown-action rules are counted for manual setup.

Tapal also reads Apple Mail `.mailsignature` files from `MailData/Signatures`
and other signature locations under the selected Mail library. Imported
signatures are stored as local import identities for the Apple Mail Import
account so users can insert old signatures while reviewing imported mail. These
local identities are read-only and do not make the import account send-capable;
sending still requires a configured provider account.

After migration, Settings > Support shows a Mail Portability review list
with unsupported rule details, imported signature rows, imported-rule summaries,
duplicate/conflict notices, and sanitized item-level errors. This list is
metadata-only and shortens local file paths to filenames where possible.

## Preservation Goals

- Preserve account and folder structure where the local layout exposes it.
- Preserve Message-ID values when available.
- Preserve date, sender, recipients, subject, body preview, raw MIME, and
  attachment metadata where available.
- Map unknown or local-only folders into custom Tapal folders instead of
  dropping them.
- Preserve supported local rule intent as Tapal rule definitions.
- Preserve Apple Mail signatures as local read-only identity signatures.
- Report duplicate message ids, same-id conflicts, verified local writes,
  imported rule/signature counts, and manual-review counts.
- Surface unsupported rules, conflicts, skipped items, and imported identities
  as review rows in Settings > Support.

## Safety Rules

- Imports are additive and should not mutate Apple Mail data.
- Apple Mail rules become local Tapal rule definitions only. Mail is not changed
  until the user previews, dry-runs, or applies those rules in Tapal.
- Apple Mail signatures become local composer identities only. They are not
  provider accounts, SMTP settings, or send permissions.
- Support review rows are metadata-only and should not quote personal
  message bodies.
- Bulk cleanup remains preview-first and approval-gated inside Tapal.
- Calendar invite response is handled through Tapal's provider-neutral iMIP flow,
  not Apple Mail UI automation.

## Acceptance

An Apple Mail user can point Tapal at a Mail `V*` directory, import messages, and
continue using Tapal folders, search, reading, categorization, local rules,
imported signatures, and MCP access without relying on Apple Mail as the active
client.

Known remaining gaps:

- Direct Apple Contacts library sync is not implemented; use exported
  `.vcf`/`.vcard` files with `Import Contacts`.
- Apple Mail account alias/default-identity mapping is not implemented yet;
  first-pass `.mailsignature` import is local and read-only.
- The importer does not read Mail.app account configuration or Envelope Index
  contents. Version/index hints do not establish complete source coverage;
  partial runs and source identity still need final recovery proof.
- Complex Apple Mail rules still need a richer manual conversion/review UI.
