# Thunderbird Migration

Status: source-backed first-pass local migration; final native/import proof is
pending. Tapal exposes Thunderbird migration in Settings > Support > Import Mail
through `Import Thunderbird`.

Tapal imports Thunderbird profiles as a first-class desktop migration path.

## Source

Thunderbird stores accounts, folders, and local messages under profile
directories. Tapal detects profiles, reads mbox and maildir-style folder stores,
and writes imported data through the local SQLite/FTS store. It also imports
first-pass address-book contacts from modern `abook.sqlite`/`history.sqlite`
property tables and printable legacy `.mab` data, and imports supported
`msgFilterRules.dat` filters into Tapal's local Rules system.

After migration, Settings > Support shows a Mail Portability review list
with unsupported filter details, imported-rule summaries, imported contact
summaries, duplicate skips, same-id conflicts, and sanitized migration errors.
The review list is metadata-only; it does not quote message bodies or store
private local profile paths.

## Preservation Goals

- Preserve profile and account context where available.
- Preserve folder structure for local and account-backed folders.
- Import mbox and maildir-style messages without requiring Thunderbird to be
  running.
- Record address book sources so contacts can be imported or reconciled by the
  personal-information layer.
- Preserve supported local filter intent as Tapal rule definitions.
- Report duplicate message ids, same-id conflicts, verified local writes,
  imported contact counts, imported filter counts, and manual-review counts.
- Surface unsupported filters, imported contacts/rules, conflicts, skipped
  items, and sanitized errors in the Settings > Support review list.

## Safety Rules

- Imports are read-only against the Thunderbird profile.
- Thunderbird filters become local Tapal rule definitions only. Mail is not
  changed until the user previews, dry-runs, or applies those rules in Tapal.
- Thunderbird migration review rows must shorten local file paths to safe source
  labels before showing errors or unsupported filter sources in the UI.
- Malformed mbox entries should fail per-message, not abort the whole migration.
- Imported folders and messages must go through Tapal's store/repository layer so
  UI and MCP state remain consistent.

## Acceptance

A Thunderbird user can detect a profile, import local messages, keep folder
structure, bring over first-pass contacts and supported filters, and use Tapal as
the active mail client and MCP server afterward.

Known remaining gaps:

- Complex Thunderbird filters now appear in the Mail Portability review list,
  but still need a richer manual conversion/editing UI.
- Account identities and provider credentials are not migrated; accounts must be
  reconnected through Tapal.
- Configured mailbox roots outside the selected profile lack a UI approval
  route. Discovery/import source identity and native-safe SQLite/WAL admission
  remain open; current contact IDs can overlap across profiles by primary
  email. These are not completed migration guarantees.
