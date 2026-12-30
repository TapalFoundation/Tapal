# Tapal Cleaning Assistant Product Plan

Date: 2026-06-18

Specification note (consolidated 2026-09-29): the former 44 phase
checkboxes were historical and are now plain specification bullets.
Their original states are preserved byte-for-byte in the private
compressed snapshot under
`Requirements/ReleaseEvidence/source-audits/2026-09-29/analysis/single-checklist-consolidation/`.
The sole current progress register is
`Requirements/Execution/tapal-ongoing-goal-checklist.md`; provider-scale
replay, exact account scope, interruption recovery, native accessibility
and 100k/250k/1M behavior remain open there until current source and
final package evidence establish them.

This plan defines Tapal's Cleaning Assistant as a first-class product surface
for users with very large mailboxes: 100,000+ messages, multiple accounts, old
newsletters, promotions, automated notifications, stale unread mail, and years
of low-value senders they do not have time to inspect manually.

The production goal is simple: Tapal should find the repeat patterns, explain
them clearly, let the user approve one group-level decision, then apply that
decision safely across every matching message it can reach.

## Research Signals

- Gmail already trains users to expect filters, labels, categories, and
  unsubscribe handling, including a manage-subscriptions view and bulk limits
  around category operations. Source: https://support.google.com/mail/answer/8151
- Users value batch cleanup when their inbox is huge. A recent Outlook cleanup
  write-up described deleting 10,767 emails in one week using sender-level and
  sweeping workflows, which matches the exact Tapal user problem. Source:
  https://www.windowscentral.com/software-apps/how-i-deleted-10-767-emails-in-one-week-with-outlook
- Specialist tools such as Clean Email compete on smart views, sender grouping,
  unsubscribe, auto-clean rules, bulk delete/archive, read/unread cleanup, and
  large-mail discovery. Source: https://clean.email/features
- One-click unsubscribe is standardized through `List-Unsubscribe` and
  `List-Unsubscribe-Post` headers. Tapal should detect and use these paths
  instead of scraping arbitrary web pages. Source:
  https://www.rfc-editor.org/rfc/rfc8058
- Commercial-mail unsubscribe is also a compliance and trust issue, not only a
  convenience feature. Tapal must show exactly what it will do and avoid
  pretending a local delete equals a sender unsubscribe. Source:
  https://www.ftc.gov/business-guidance/resources/can-spam-act-compliance-guide-business

## Current Tapal Foundation

Tapal already has useful foundations, but they are not yet a production
Cleaning Assistant:

- `src/Tapal.Domain/Intelligence/MailCategorization.cs` has deterministic
  categorization, triage, and bulk cleanup previews.
- `src/Tapal.UI/Services/CleaningAssistantService.cs` now scans local message
  summaries beyond the visible UI page, parses raw MIME list/unsubscribe headers
  when available, builds explainable sender/category/list/old-unread/attachment/
  protected groups, and returns read-only recommended-action previews.
- `src/Tapal.Ai/AiMailboxIntelligenceService.cs` has local newsletter cleanup
  suggestions, unsubscribe suggestions, priority inbox, and inbox-zero coaching.
- The app has local-only AI gating, explainability, approval queue, audit log,
  sender safe/block preferences, mail rules with dry run, bulk progress, and
  undo for move-style actions.
- Raw MIME is stored for synced messages, so Tapal can parse headers such as
  `List-Unsubscribe`, `List-ID`, sender, recipient, and campaign-like metadata.
- The current UI exposes a primary `Cleanup Cockpit` workspace with scan
  status, grouped candidates, samples, risk, confidence, signals, approval
  checklist, a highlighted selected-action command card, unsubscribe header
  status, local preferences, and recovery/batch status. It does not yet execute
  unsubscribe or manage provider-scale mutation batches end to end.

## User Problems To Solve

- Mailboxes are too large to inspect message by message.
- The same sender or mailing list may appear across many accounts.
- Promotions, newsletters, receipts, social notifications, security alerts,
  calendar updates, product updates, and no-reply mail need different treatment.
- A user wants one group action: unsubscribe, archive, mark read, junk, trash,
  move, label/category, block sender, or keep/safe.
- Users fear accidental deletion of important mail, so every group needs a
  preview, samples, reason, confidence, and undo or recovery story.
- Unsubscribe must be real when supported, not just local deletion.
- Cleanup should be resumable because provider APIs throttle, laptops sleep,
  accounts disconnect, and massive jobs can take hours.

## Production Feature Shape

The Cleaning Assistant should be a dedicated primary surface, accessible from
the toolbar, command palette, and companion rail.

Core views:

- Dashboard: total messages scanned, accounts included, storage estimate,
  unread estimate, cleanup candidates, and risk levels.
- Group list: flexible groups by sender, domain, list ID, category, age,
  unread state, attachment size, provider folder, label/category, and model
  similarity.
- Group detail: sample messages, accounts/folders touched, oldest/newest date,
  unread count, storage estimate, detected unsubscribe method, confidence, and
  why Tapal grouped the messages.
- Operation preview: exact count, target action, provider support, messages
  that will be skipped, warning level, and undo/recovery behavior.
- Execution queue: running batches, provider throttling, retry state,
  cancellation, resume, and completed audit entries.

Supported group-level actions:

- Unsubscribe only.
- Unsubscribe and archive.
- Unsubscribe and mark read.
- Archive.
- Mark read.
- Move to folder.
- Apply label or category.
- Move to Junk.
- Move to Trash.
- Block sender and move future mail to Junk.
- Keep, safe-list, or never suggest this group again.

## Grouping Model

Tapal should support flexible grouping rather than a single hardcoded category
tree:

- Sender address and normalized sender domain.
- `List-ID`, `List-Unsubscribe`, and mailing-list headers.
- Subject/campaign pattern, such as weekly digest, daily sale, receipt, OTP, or
  calendar response.
- Provider category or label, such as Gmail Promotions or Outlook category.
- Mailbox folder, including spam/junk/trash/archive.
- Read/unread, age, size, attachment presence, and interaction history.
- Local semantic similarity when embeddings are enabled.
- User-created grouping rules, such as "anything from these five senders".

Every group must preserve explainability:

- Why this group exists.
- Which signals were used.
- How many accounts and folders are involved.
- Which messages are excluded because they look sensitive or risky.
- Whether the group is safe for bulk action, needs review, or is blocked.

## Safety Rules

- No cloud processing by default. Cleaning analysis follows Tapal's local-only
  AI posture.
- No delete, junk, unsubscribe, or cross-account mutation without explicit
  user approval.
- Destructive actions require a preview and stronger confirmation once the
  affected count crosses a threshold.
- Finance, medical, legal, government, job, security, family, and human-thread
  mail are high-risk by default and cannot be auto-deleted.
- Known safe senders and user-kept groups override model suggestions.
- Every batch writes an audit entry and per-message operation records.
- Provider throttles pause the batch instead of hammering the server.
- Undo is required for local move/delete/archive where possible; irreversible
  remote unsubscribe must show clear non-undo wording.
- The app must separate "unsubscribe request sent" from "sender confirmed".

## Data Model Work

Add durable local tables or equivalent store documents:

- `cleaning_scan_runs`: scope, account IDs, started/completed timestamps,
  message counts, model/index version, and status.
- `cleaning_groups`: stable group ID, grouping strategy, label, confidence,
  risk, counts, sample IDs, and recommended actions.
- `cleaning_group_members`: group ID, message ID, account ID, folder ID, reason,
  risk flags, and eligibility.
- `unsubscribe_candidates`: message ID, list headers, one-click support,
  mailto/http target, sender, last-seen time, and verification status.
- `bulk_operation_batches`: requested action, group ID, scope, approval text,
  started/completed timestamps, status, and undo status.
- `bulk_operation_items`: batch ID, message ID, provider operation, result,
  retry count, error, and remote acknowledgement.

## Implementation Phases

### Phase CA1 - Full-Mailbox Discovery

- Add a paged scanner over all local message summaries, not only the current
  `PageSize = 100` UI page.
- Parse raw MIME headers for `List-ID`, `List-Unsubscribe`,
  `List-Unsubscribe-Post`, sender, delivered-to, and campaign signals.
- Normalize senders, domains, and mailing-list identities across accounts.
- Add deterministic subject/campaign pattern grouping for repeated weekly
  digests, daily briefings, daily deals, product updates, receipts/shipments,
  and security alerts.
- Persist scan runs and redacted candidate groups locally without duplicating
  message bodies, samples, or raw MIME into config JSON.
- Add normal-suite scanner scale tests for 100k, 250k, and 1M local
  summaries using a paged synthetic local store.

### Phase CA2 - Read-Only Assistant UI

- Add a Cleaning Assistant entry point in command palette and rail.
- Keep the primary Cleaning Assistant entry point in the right-rail app
  menu instead of adding another mail-toolbar button.
  - 2026-07-08 update: this supersedes the older toolbar-entry note. Tapal's
    current IA keeps app-wide destinations in the right rail with Calendar,
    Contacts, AI, Operations, Settings, Commands, and Shortcuts, while the mail
    toolbar stays scoped to account/message actions plus search.
- Show dashboard scan summary plus groups for newsletters, promotions, old unread, large mail,
  no-reply notifications, calendar noise, receipts, social updates, and risky
  groups.
  - 2026-07-08 update: the dashboard now reads as a primary cleanup cockpit
    with a four-step `Scan / Review / Approve / Recover` workflow strip and a
    calmer user-facing companion rail.
  - 2026-07-09 update: the workflow strip is now a VM-backed five-stage stage
    map: `Scan`, `Review`, `Approve`, `Apply`, and `Recover`. Each stage has a
    current/done/ready state, receipt detail, and accessibility label; active
    provider replay stays in `Apply`, while resolved or cancelled batch receipts
    move the cockpit into `Recover`.
  - 2026-07-09 update: the cleanup detail pane now has a no-groups guide instead
    of a blank right pane. Before a group is selected, Tapal explains local scan,
    review, protected mail, explicit approval, and apply/recover receipts, with
    safe Connect/Scan actions that do not mutate provider mail.
- Show group detail with samples, reasons, accounts/folders, confidence, and
  recommendation.
- Group the selected action, impact, provider coverage, and apply command
  into one clear approval card before the checklist.
  - 2026-07-08 update: the selected-group detail now starts with
    `Approve This Group` and a highlighted `Selected Action` card, while the
    existing confirmation, unsubscribe, local preference, sender trust, rule,
    and sample review paths remain intact.
- Make subscription cleanup visible in the selected-group approval flow.
  - 2026-07-08 update: a dedicated `Subscription Cleanup` lane now appears
    directly below the selected-action card and labels each group as
    `One-click ready`, `Draft ready`, `Manual link`, or `No header`, preserving
    the existing confirmation and draft-review boundaries.
- Add polished empty/loading/error/rate-limited states for the assistant itself.
  - 2026-06-19 update: the no-account/no-groups empty state now explains
    grouped cleanup decisions, safe approval boundaries, and `Connect Mail` /
    `Scan Local Mail` next steps. Connected-empty now says the local scan found
    no cleanup groups instead of asking the user to connect mail again. Loading
    explains that Tapal reads local summaries and safe headers without copying
    bodies into cleanup logs. Error and rate-limited states have distinct retry
    and Audit actions, with rate-limit copy framed as a provider pause/retry
    window.

### Phase CA3 - Preview And Approval Planner

- Build local operation previews for mark-read, archive, junk, and trash.
- Add standards-based unsubscribe previews for RFC 8058 one-click, `mailto:`,
  and web unsubscribe headers without executing network actions.
  - 2026-07-08 update: the UI now exposes those capabilities beside the
    selected action instead of burying unsubscribe options lower in the
    inspector, while arbitrary web unsubscribe remains manual.
- Add previews for move, label/category, block sender, and block-plus-junk
  combinations.
- Reuse existing Tapal command paths, undo stack, policy gates, and audit
  for local mark-read/archive/junk/trash/move/label/block-junk execution.
- Add per-group risk scoring and blocked-action explanations.
- Add tests proving preview counts match executed counts and that high-risk
  messages are excluded.
  - 2026-07-07 progress: Cleaning Assistant groups now carry explicit eligible
    and protected counts plus protected message ids. Mixed groups remain
    actionable for safe messages, while protected finance/security-style
    messages are shown as skipped and excluded from execution.

### Phase CA4 - Standards-Based Unsubscribe

- Parse and display RFC 8058 one-click unsubscribe paths when headers allow
  them.
- Parse and display `mailto:` unsubscribe paths before any future send.
- Implement RFC 8058 one-click unsubscribe execution after explicit approval.
- Implement `mailto:` unsubscribe preparation with visible recipient/subject
  preview before sending.
- Track unsubscribe requested, failed, deferred, and user-cancelled states in
  a local redacted history store.
- Never scrape arbitrary unsubscribe pages in the first production version.
- Add provider and network failure tests for one-click unsubscribe POST
  behavior.
- Add combined `Unsubscribe + Archive` and `Unsubscribe + Mark Read` actions
  that run local cleanup only after an explicitly approved RFC 8058 one-click
  request succeeds.
  - 2026-06-20 progress: combined actions share the one-click confirmation
    modal, record redacted unsubscribe history, then reuse Tapal's archive or
    mark-read command paths, provider replay queue, bulk progress, audit log,
    and redacted operation-batch ledger. `mailto:` unsubscribe remains
    draft-only, with no automatic archive/mark-read follow-up.

### Phase CA5 - Provider-Scale Execution

- Execute approved local mark-read/archive/junk/trash/move/label/block-junk
  groups through Tapal's provider-neutral queued operation model and local
  blocked-sender preference store.
- Execute one-click-success follow-up cleanup for combined unsubscribe
  groups through the same provider-neutral archive/mark-read queues.
- Persist redacted Cleaning Assistant operation-batch history with per-item
  queued/completed/skipped/failed states and queue operation IDs.
- Allow cancellation of queued provider replay for the latest Cleaning
  Assistant batch without storing mail content in the batch ledger.
  - 2026-07-09 update: replay cancellation is only presented when a persisted
    batch has at least one queued provider replay item with a queue operation ID.
    Clean and Settings show `No queued cleanup replay is waiting yet.` instead
    of dead-end cancel controls when there is nothing to stop, and the native
    macOS accessibility action is hidden in the same state. Focused UI tests,
    Release build, package refresh, packaged smoke, and Computer Use inspection
    passed for the no-replay state.
- Execute remaining batches through provider-neutral operations for Gmail, Graph, IMAP,
  and local-only state.
- Add throttling, backoff, resume, and partial-failure recovery across real
  provider replay.
  - 2026-06-19 progress: queued provider replay now schedules failed items with
    provider `Retry after` or exponential backoff, hides them from due replay
    until `AvailableAt`, keeps them visible in the backlog, and labels paused
    retry separately from manual-review failures. Live provider certification,
    app restart/sleep stress, and full long-job recovery remain open.
- Support "apply to all matching messages" across multiple accounts with
  provider capability checks.
  - 2026-06-19 progress: each selected Cleaning Assistant action now shows an
    account-scope capability summary before apply. Move/label previews explain
    same-account coverage and skipped accounts; label/category execution is
    local-only for providers without native label/category replay instead of
    queueing unsupported IMAP `ApplyLabel` replay. At that point, automatic
    per-account target matching and live-provider certification remained open.
  - 2026-06-19 progress: local automatic per-account target matching is now
    implemented for move and label/category actions. Tapal resolves a matching
    destination/label inside each affected account by exact ID, well-known kind,
    provider path, or custom name, skips only accounts without a safe match, and
    records an explicit per-item skipped reason. Live Gmail/Graph/IMAP provider
    certification, provider-specific edge cases, and long-running real mailbox
    stress remain open.
- Add progress UI that remains useful for long-running jobs.
  - 2026-06-19 progress: the latest Cleaning Assistant operation batch now
    reconciles against the pending provider replay queue by operation ID and
    shows a progress bar plus ready/paused/review/cancelled/resolved counts in
    Clean and Settings surfaces. Full multi-batch job dashboards, restart/sleep
    stress, and live-provider certification remain open.
  - 2026-06-20 progress: the selected group detail now has an approval checklist
    that summarizes scope, risk/signals, selected action, provider coverage, and
    recovery/audit before Apply. High-risk groups show a review-first checklist
    warning, and recovery copy distinguishes irreversible unsubscribe requests,
    local preference reversal, provider replay/cancellation, local-only labels,
    and skipped cross-account targets.
	  - 2026-06-20 progress: the Clean workspace and Settings > Cleanup now surface
	    a recent multi-batch dashboard from the persisted redacted operation ledger.
	    Each batch card shows action/group, state, requested/completed/skipped/failed
	    counts, replay progress, ready/paused/review counts, and redacted
	    operation-state previews. Full restart/sleep stress and live-provider
	    certification remain open.
	  - 2026-06-23 progress: persisted Cleaning Assistant batch cards now derive a
	    plain-language next step from the queued operation ledger: ready for the
	    next sync, paused with the earliest retry time, needs Diagnostics review,
	    fully resolved with audit retained, or cancelled with a new cleanup decision
	    required. Replay labels also include skipped/cancelled counts and the next
	    step is included in the batch accessibility label. Live provider
	    certification and restart/sleep stress remain open.
	  - 2026-06-20 progress: the core decision buttons are now exposed in the macOS
	    native accessibility tree. `Apply Decision` stays discoverable from the
	    Clean workspace, while the view-model router rejects invalid or duplicate
	    pending-confirmation attempts; `Confirm Cleanup` and `Cancel Cleanup`
    preserve the explicit confirmation safety model for keyboard/automation
    users.

### Phase CA6 - Personalization And Learning

- Add local user feedback for keep group, never suggest, and remember the
  selected cleanup action.
- Keep Cleaning Assistant personalization inspectable and reversible through
  a local preference summary and clear-preferences action.
- Add safe-sender and blocked-sender feedback directly from Cleaning
  Assistant groups beyond the current blocked-sender action path.
- Turn repeated approvals into optional local rules.
- Learn group labels locally from user decisions.
  - 2026-06-19 progress: Cleaning Assistant groups now show locally learned
    keep-for-review and remembered-action labels/details from the reversible
    preference store; hidden groups remain filtered; clearing preferences removes
    the learned UI state. Preferences still avoid storing message bodies,
    samples, previews, or raw MIME.
  - 2026-06-22 progress: the selected group's direct actions now expose ordered
    keyboard focus, automation names, and safety help text. Keep, Never Suggest,
    Remember Action, and Clear Preferences are described as local preference
    changes; Mark Safe and Block Senders are described as future sender policy;
    Create Rule explains that the generated rule remains reviewable before
    saving. The sample-message evidence list is now a named focusable review
    region with subject/sender/read-state/risk accessibility labels.

### Phase CA7 - Local AI Enrichment

- Use deterministic fallback to improve group naming, summary,
  sensitivity detection, and recommended actions.
- Keep AI suggestion-only; actual mutations still flow through CA3/CA5.
- Add explanation strings that cite concrete signals rather than vague model
  authority.
- Add optional enrichment for naming and summary quality through a supported
  OS-provided local capability or an explicitly consented private Tapal Server
  request after the deterministic path is stable. Do not add App-owned weights
  or an inference runtime; keep deterministic cleanup complete with AI off.
  - 2026-07-07 progress: each cleanup group now carries a local evidence
    summary that cites scope, grouping reason, unsubscribe availability, concrete
    signals, protected-risk skips, and eligible recommendation counts. The
    selected Clean detail and accessibility labels expose the same explanation
    without allowing automatic mutation.

### Phase CA8 - Human Smoke And Reliability Gate

- Test with seeded huge mailboxes, real provider test accounts, flaky network,
  locked keychain, token expiry, provider throttles, and app restart mid-batch.
- Run Computer Use review of dashboard, group detail, preview, execution,
  undo/recovery, and failure states.
- Verify text does not overlap at compact, laptop, desktop, and ultrawide sizes.

## Release Gates

Cleaning Assistant is production-ready only when:

- It can scan at least 250k local message summaries without blocking the UI.
- It creates stable, explainable groups across all configured accounts.
- It previews every group-level mutation before execution.
- It can apply approved actions across thousands of messages with progress,
  throttling, cancellation, resume, audit, and recovery.
- It uses standards-based unsubscribe where available and labels local-only
  cleanup honestly where unsubscribe is unavailable.
- It protects high-risk mail and honors safe/blocked/keep preferences.
- It passes human UI smoke, scale tests, provider tests, and sensitive-content
  scans.
