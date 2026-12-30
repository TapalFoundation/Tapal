# Provider And Action Certification

Updated: 2026-09-29 (GMX.com/mailbox.org setup-source inventory; broad classifications last reviewed 2026-08-02)

Public projection: `docs/release/public-readiness-status.md`. The sole
current task/completion authority is the private organization
`Requirements/Execution/tapal-ongoing-goal-checklist.md`; exact dated
evidence remains in the private workspace.

The machine-readable source is
`docs/release/provider-action-certification.json`. This report deliberately
separates source/fixture capability from approved live-provider certification.
No provider is currently live-certified for a production claim.

The JSON now contains an `exactReviewLedger`: 14 listed provider families × the 26
actions in production-plan §8.2 = 364 distinct provider/action rows. Each row
contains ten named claim-surface review slots (3,640 slots in total): setup,
Settings, disabled-action tooltip, Cleaning Assistant, composer, reader,
README, release notes, support export, and marketing. The action phrases and
line numbers are a dated source snapshot; a later plan edit requires a new
source comparison. The legacy nine-group classifications remain unchanged and
are not inherited by the exact rows.

Every exact row is currently **unreviewed**: classification, account scope,
reviewer, verification date, expiry, limitation, and source evidence are
missing; its live certification is `missing`. Every claim-surface value is
`null`. This means the complete `missingSurfaceReviewTemplate` applies: even
claim presence and wording are unknown. A `null` slot must never be read as
proof that the app makes no claim on that surface. An explicit reviewed object
will be needed for both present and absent claims, with reviewer, date,
evidence, and expiry. The six additional families named in
`unrepresentedCanonicalFamilies` have no provider row here and remain outside
this 364-row inventory. This structure is a dated provider claim/evidence
inventory and release-gate input, not certification or a second task queue.
Actionable provider work stays in the private sole checklist.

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
| Yahoo built-in / AOL manual | Yahoo IMAP/SMTP profile; AOL requires custom server settings | Provider-limited | AOL has no verified built-in profile or authentication route; live action/recovery evidence is absent |
| Fastmail | IMAP/SMTP profile | Provider-limited | Live action/recovery evidence |
| Zoho | Built-in IMAP/SMTP profile with app-password guidance | Provider-limited | Account/datacenter-specific server confirmation and approved live action/recovery matrix absent |
| GMX.com | Built-in profile for exact `gmx.com` addresses; IMAP-enable/app-password guidance | Provider-limited | IMAP enablement, authentication, action and recovery need approved live evidence; other GMX domains remain custom |
| mailbox.org | Built-in profile for exact `mailbox.org` addresses; main-login/2FA app-password guidance | Provider-limited | Authentication, action and recovery need approved live evidence; custom-domain discovery remains manual |
| GoDaddy Professional | IMAP/SMTP profile | Provider-limited | SMTP policy and live send/mutation/recovery evidence |
| GoDaddy Microsoft 365 | Graph-intended | Provider-limited | Correct tenant OAuth and live policy matrix |
| Gmail/Outlook standards fallbacks | Hidden from release claims | Provider-limited | Auth policy and semantic differences unverified |
| POP3 | Hidden import/read-only | Not advertised | Daily sync/send/mutation unsupported |

## Gates

- `bash scripts/provider-matrix.sh --validate-only` validates schema, provider
  coverage, nine-group and exact-action coverage, all ten claim-surface slots,
  classification vocabulary, and existing evidence paths. It accepts explicit
  `unreviewed`/`missing` values and never certifies a provider.
- `bash scripts/provider-matrix.sh --contract-only` also runs provider-focused
  contract/integration/UI tests without touching a real account.
- `bash scripts/provider-matrix.sh --certified-real-accounts` is the strict
  release gate. It fails until every release-advertised provider has a passed,
  dated, repository-local, redacted live evidence record and no core mail
  action is unsupported. It also requires dated, reviewed exact-action and
  claim-surface records; a provider-level pass cannot bypass missing exact
  rows. Cleanup and PIM actions must still be classified, but may remain
  explicitly provider-limited or unsupported where the provider does not offer
  them. Live evidence and human sign-off remain missing at this snapshot.

Credentials, tokens, personal addresses, private subjects, and raw provider
transcripts must never be placed in this matrix or its evidence files.

Zoho profile configuration follows the current official
[IMAP/SMTP configuration](https://www.zoho.com/mail/help/imap-access.html?src=mail-contact)
and [app-specific password](https://help.zoho.com/portal/en/kb/accounts/manage-your-zoho-account/articles/mfa-application-specific-passwords)
guidance. Zoho's account-specific Server Configuration remains authoritative
when regional or organization endpoints differ from the default profile.

GMX.com setup defaults use [GMX IMAP server data](https://support.gmx.com/pop-imap/imap/server.html),
[IMAP enablement](https://support.gmx.com/pop-imap/toggle.html), and
[application-specific passwords](https://support.gmx.com/security/2fa/application-specific-passwords.html).
Only exact `gmx.com` addresses are auto-recognized. mailbox.org defaults use its
[email configuration](https://kb.mailbox.org/en/business/e-mail/e-mail-configuration/)
and [email app-password](https://kb.mailbox.org/en/business/security-and-privacy/e-mail-password/)
guidance; only exact `mailbox.org` addresses are auto-recognized. These are
source-derived setup defaults, not approved live-provider certification.
