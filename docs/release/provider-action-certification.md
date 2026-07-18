# Provider And Action Certification

Updated: 2026-07-13

Public authority: `docs/release/public-readiness-status.md`; detailed evidence remains in the private workspace production plan.

The machine-readable source is
`docs/release/provider-action-certification.json`. This report deliberately
separates source/fixture capability from approved live-provider certification.
No provider is currently live-certified for a production claim.

The current provider-neutral account store passes a real child-process
atomic-write crash test on the local host filesystem. That evidence protects
local configuration integrity but does not promote any provider classification
or replace approved live revoke/remove/reconnect certification.

DAV, Gmail, and Microsoft Graph fixture PIM paths now persist exact Tapal
source-account ownership, and local removal preserves unowned/other-account
rows while deleting only explicitly owned PIM and related local cache metadata.
This improves the local safety boundary but does not prove a live provider
sync, writeback, tombstone, conflict, revocation, or removal effect. No
classification in the machine-readable matrix is promoted by this slice.

## Classification Rules

- `Certified Native`: approved live evidence proves the provider-native path.
- `Certified Standards`: approved live evidence proves the standards path.
- `Provider-Limited`: some foundation exists, but a provider behavior, action,
  recovery path, or live certification is incomplete.
- `Local Fallback`: Tapal performs the behavior locally and does not claim a
  matching server feature.
- `Imported or Read-Only`: data can be imported/read but is not a normal synced
  mailbox.
- `Manual Setup`: a user must enter mail-host details or an app password.
- `Unsupported`: the action must be hidden or explained as unavailable.

## Current Truth

| Provider family | Current route | Release claim now | Primary blocker |
| --- | --- | --- | --- |
| Gmail native | Native browser OAuth + Gmail API contracts | Provider-limited | Production desktop client registration/consent approval and approved live authorize/refresh/revoke/remove/reconnect/action matrix |
| Microsoft/Outlook/M365 | Native browser OAuth + Graph contracts | Provider-limited | Production client/tenant/publisher configuration and approved live authorize/refresh/remove/reconnect/action matrix |
| Custom domains | Manual IMAP/SMTP | Provider-limited | Cross-server live sync/send/mutation/recovery matrix |
| iCloud | IMAP/SMTP profile | Provider-limited | App-password lifecycle and live action/recovery evidence |
| Yahoo/AOL | IMAP/SMTP profile | Provider-limited | Authentication-policy and live action/recovery evidence |
| Fastmail | IMAP/SMTP profile | Provider-limited | Live action/recovery evidence |
| Zoho | Manual IMAP/SMTP only | Provider-limited | Built-in profile and live matrix absent |
| GoDaddy Professional | IMAP/SMTP profile | Provider-limited | SMTP policy and live send/mutation/recovery evidence |
| GoDaddy Microsoft 365 | Graph-intended | Provider-limited | Correct tenant OAuth and live policy matrix |
| Gmail/Outlook standards fallbacks | Hidden from release claims | Provider-limited | Auth policy and semantic differences unverified |
| POP3 | Hidden import/read-only | Not advertised | Daily sync/send/mutation unsupported |

## Gates

- `bash scripts/provider-matrix.sh --validate-only` validates schema, provider
  coverage, action coverage, classification vocabulary, and evidence paths.
- `bash scripts/provider-matrix.sh --contract-only` also runs provider-focused
  contract/integration/UI tests without touching a real account.
- `bash scripts/provider-matrix.sh --certified-real-accounts` is the strict
  release gate. It fails until every release-advertised provider has a passed,
  dated, repository-local, redacted live evidence record and no core mail
  action is unsupported. Cleanup and PIM actions must still be classified, but
  may remain explicitly provider-limited or unsupported where the provider does
  not offer them.

Credentials, tokens, personal addresses, private subjects, and raw provider
transcripts must never be placed in this matrix or its evidence files.
