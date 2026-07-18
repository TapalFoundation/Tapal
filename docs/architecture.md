# Tapal Avalonia Architecture

Tapal is a cross-platform Avalonia application with Mail as its first product
mode. Desktop, Android, iPhone, and iPad hosts attach the same shared root view;
layout and native integrations adapt by platform while behavior remains behind
provider-neutral contracts. The embedded MCP surface and every provider use the
same domain services and local store as the human UI.

## Runtime Shape

```text
Platform host
    -> Tapal.Bootstrap composition
    -> Tapal.UI shared Avalonia view
    -> Tapal.Application use cases
    -> Tapal.Domain contracts and policy
    -> Tapal.Data local SQLite/FTS store
    -> Tapal.Ai local-first mailbox intelligence
    -> Tapal.Sync operation queue and provider sync
    -> Tapal.Providers.* direct provider integrations
    -> Tapal.Release release gates and sanitized diagnostics

External agents
    -> Tapal.Mcp stdio or loopback HTTP
    -> same Tapal.Domain/Application behavior
```

The important rule is single-path behavior: if a human clicks Archive and an
agent calls `mail_move` to archive, both paths must run through the same command
service and policy gates.

## Project Boundaries

- `Tapal.Domain`: provider-neutral mail/calendar/contact models, service
  contracts, product policy, and agent policy. Historical `Tapal.Core.*`
  namespaces remain temporarily for source compatibility.
- `Tapal.Application`: inward-facing use-case boundary; references only Domain.
- `Tapal.Infrastructure`: aggregate of runtime implementation modules; never
  references UI or executable platform hosts.
- `Tapal.UI`: shared Avalonia shell and MVVM view models. Its root is a
  `UserControl` used by desktop and single-view lifetimes.
- `Tapal.Bootstrap`: dependency composition and the local MCP executable path.
- `Tapal.Platform.Desktop`: macOS, Windows, and Linux executable host.
- `Tapal.Platform.Android`: Android executable host.
- `Tapal.Platform.iOS`: shared iPhone and iPadOS executable host.
- `Tapal.Data`: SQLite/FTS local store, migrations, raw MIME/blob storage,
  attachment hashing, contact/calendar repositories, query services, and queued
  operation persistence.
- `Tapal.Ai`: local-first mailbox intelligence, connector abstractions,
  opt-in embedding generation, priority/digest/follow-up detection, and
  suggestion-only workflows.
- `Tapal.Sync`: sync engine contracts and queued operation model.
- `Tapal.Mcp`: MCP tool catalog, official C# SDK stdio host, loopback HTTP
  JSON-RPC endpoint, client registry, policy gates, rate limits, and audit sink.
- `Tapal.Platform`: OS integration contracts for secure storage, notifications,
  paths, tray/menu, and file dialogs.
- `Tapal.Providers.*`: native provider implementations for generic
  IMAP/SMTP/POP, CalDAV/CardDAV, Gmail, and Microsoft Graph.
- `Tapal.Import.*`: local Apple Mail and Thunderbird migration services wired
  into Settings > Diagnostics for provider-safe imports.
- `Tapal.Release`: package target model, alpha/beta/stable gates, performance
  budgets, security checklist, and crash diagnostic sanitization.

The dependency rules and current transitional UI coupling are documented in
`docs/architecture/repository-structure.md` and enforced by
`Tapal.ArchitectureTests`.

## Phase 3 Provider Baseline

`Tapal.Providers.ImapSmtp` now owns the first direct-provider slice:

- MailKit/MimeKit gateways for IMAP folder discovery, message summary/body
  fetch, draft append, move/delete, read/flag mutation, SMTP send, and POP
  support.
- Provider profiles for iCloud, Yahoo, Fastmail, Gmail-over-IMAP, and
  Outlook-over-IMAP.
- Folder normalization into Tapal's provider-neutral inbox/sent/drafts/trash/
  junk/archive/all-mail/custom model.
- `ImapSmtpSyncService`, which writes all provider-visible state through
  `ILocalMailStore` and replays queued operations through the protocol gateways.
- Provider-neutral queued operation payloads are serialized/deserialized through
  `ProviderNeutralMailOperationPayloads`; UI, MCP, and IMAP replay use the same
  `SendMailRequest`, `SaveDraftOperation`, move/delete/read/flag/archive record
  shapes.
- Provider imports persist provider message IDs beside stable Tapal message IDs
  so queued remote operations can target the provider-visible message.
- Retry bookkeeping through the local operation queue: successful replay marks
  operations complete; failures stay pending with attempt count and error text.

The baseline is intentionally provider-contract tested with fake gateways and
the real SQLite store. Real account smoke tests remain manual until provider
secrets and test accounts are handled safely.

## Phase 4 Desktop Client MVP

`Tapal.App` now presents the mailbox as an actual desktop client rather than a
status dashboard:

- Account and folder navigation is loaded from `IMailQueryService`.
- Unified inbox, folder views, search, reading pane, thread context, attachment
  metadata, and compose/reply/forward flows are driven by the local store.
- Send and draft actions enqueue operations through `IMailCommandService`; local
  read/flag/archive/delete state changes use the same command service surface
  and the shared provider-neutral payload contract.
- HTML mail is rendered as sanitized display text by removing executable blocks,
  event handlers, and resource links before it reaches the reading pane.
- Settings, onboarding, destructive confirmations, undo, and audit log are in
  the desktop workflow.

The current app no longer seeds local demo data. First launch is clean: users
start in Setup Assistant, add accounts from the left sidebar or Settings, and
mail views are driven only by accounts in the local store. Real credential
capture and provider settings persistence remain alpha work.

## Phase 5 MCP Agent Access

`Tapal.Mcp` now owns the first real agent access layer:

- The frozen 27-tool catalog is exposed through MCP tool descriptors with
  read-only/destructive/idempotent annotations and JSON schemas.
- Stdio is hosted through the official C# `ModelContextProtocol` SDK, with
  `Tapal.App --mcp-stdio` as the helper command and `TAPAL_MCP_TOKEN` as the
  per-client launch secret.
- Loopback HTTP is local-only and rejects non-loopback host bindings; it exposes
  the same JSON-RPC tool list/call path for local multi-agent use.
- Client registrations store only hashed tokens in the platform secret store.
  Tokens can be revoked, and each client has a named policy and request limit.
- Tool execution uses the same `IMailQueryService` and `IMailCommandService` as
  the UI. Read-only clients can list/read/search. Draft-only clients can queue
  drafts. Send and destructive actions either execute, deny, or return
  `requires_confirmation` according to the in-app policy.
- MCP mail mutations enqueue the same provider-neutral operation payload records
  as the desktop UI, including provider message IDs and folder provider paths
  when they are available from the local store.
- Every tool call/list operation writes an MCP audit event, and the Avalonia MCP
  panel mirrors those events into the user-visible audit log.
- Tapal now generates and installs host configs for Codex Desktop/Terminal,
  Claude Code Desktop/Terminal, Claude Desktop, Antigravity 2.0/CLI, and LM
  Studio. These configs launch `Tapal.App --mcp-stdio` automatically with a
  scoped local token. Ollama Desktop and the `ollama` CLI are shown as
  bridge-required because they do not provide a native MCP host config surface.
  The source-backed connection map lives in `docs/mcp-auto-connect.md`.

Calendar and contact tools use the same local personal-information service as the
desktop Calendar and Contacts sections. Read-only clients can inspect approved
PIM context, while calendar mutations still pass through the same policy/audit
path as mail actions.

AI tools also run through MCP policy. They require read-mail plus `UseAi`, return
suggestions only, and never bypass draft/send/destructive gates.

## Phase 6 Parity And Migration

Phase 6 moves the useful legacy Apple Mail behavior into native services:

- `Tapal.Core.Intelligence` ports the deterministic triage and categorization
  rules from the TypeScript adapter, including safe-to-delete category metadata
  and bulk cleanup previews.
- `Tapal.Core.Calendar` ports the zero-dependency iCalendar/iMIP parser and
  REPLY generator. MCP `mail_read` and `mail_calendar_invites` can now surface
  local invites, and `mail_calendar_respond` can produce an iMIP reply draft.
- Apple Mail and Thunderbird import services are wired into Settings >
  Diagnostics. They import local messages, raw MIME, decoded attachments, and
  supported local rules into Tapal-owned stores without mutating source apps or
  provider mailboxes.

Remaining parity gaps are explicit: Apple Calendar UI automation is intentionally
not carried forward into the native cross-platform client. Calendar behavior now
belongs to Tapal's provider-neutral PIM layer and provider sync paths.

## Phase 7 Native Provider Backends

Phase 7 adds the native-provider shape for the "all email" target without
forking the UI or MCP paths:

- `Tapal.Providers.Gmail` now defines a Gmail API gateway contract, a
  bearer-token HTTP client, and `GmailSyncService`. It maps Gmail labels to
  Tapal labels/folders, preserves Gmail thread IDs, imports message bodies/raw
  MIME/attachments into the local store, replays queued send/draft/read/star/
  archive/trash/delete operations, accepts provider-neutral queue payloads from
  the app/MCP path, and surfaces rate-limit retry guidance as actionable queue
  errors.
- `Tapal.Providers.Graph` mirrors that shape for Microsoft Graph mail with a
  bearer-token HTTP client. It maps folders and categories, preserves
  conversation IDs, imports attachments/raw MIME, and replays send/draft/move/
  read/flag/delete operations through a swappable Graph gateway. It also
  translates provider-neutral queue payloads into Graph-specific replay
  requests.
- `BackgroundSyncCoordinator` dispatches exact native OAuth profile IDs
  (`gmail` and `microsoft-graph`) to those native sync services, runs queued
  operation replay after sync, and keeps `gmail-imap`/`outlook-imap` fallback
  profiles on the generic IMAP/SMTP path.
- `AccountSetupService` can provision native Gmail/Graph account records through
  `IAccountProvisioningService` once an OAuth bearer token is available. It saves
  the token in the platform secret store, runs the first native sync, and
  exposes Gmail API / Microsoft Graph metadata through account profiles.
- The generic provider path is hardened with `ProviderProfileResolver`, so
  iCloud, Yahoo, Fastmail, Gmail-over-IMAP, Outlook-over-IMAP, and custom
  IMAP/SMTP setup all resolve into explicit user-actionable paths.
- `ProviderCapabilityMatrix` is now the single provider-readiness surface. The
  Avalonia provider panel displays it, and MCP `mail_accounts` returns the same
  matrix to local agents.

The remaining production credential work is the interactive OAuth/account
authorization and token-refresh flow. The provider HTTP clients already consume
bearer tokens from the secure-store path, so that later OAuth work plugs into
the existing provisioning, sync, queue, store, UI, and MCP contracts without
changing provider behavior.

## Phase 8 Calendar, Contacts, And PIM

Phase 8 adds the first unified personal-information layer, with mail, calendar,
contacts, UI, and agents all sharing one local source of truth:

- `IPersonalInformationService` defines provider-neutral contact and calendar
  operations. `SqliteLocalMailStore` implements it beside the mail query/command
  services, so UI and MCP consumers cannot bypass the local store for visible
  personal data.
- The SQLite schema now backs contacts, calendar events, contact-card lookups,
  recipient autocomplete, upcoming-event queries, and create/delete calendar
  operations. Contact cards include related-message counts and last-message
  timestamps derived from local mail history.
- `Tapal.Providers.Dav` adds CalDAV/CardDAV sync foundations. It can read DAV
  calendar/address-book objects, parse iCalendar and vCard content, write unified
  store records, and provide a basic create/delete event path.
- Gmail and Microsoft Graph gain native personal-information sync gateways beside
  their mail gateways. Calendar/contact data from those providers lands in the
  same store contracts used by DAV, UI, and MCP.
- The Avalonia shell now keeps Calendar and Contacts in the right companion rail
  with event lists, local event create/update/delete, contact search, contact
  cards, and recipient suggestions.
- MCP exposes calendar list/search/create/delete and contact list/search/card
  tools through the per-client policy model. `ReadCalendar`, `ModifyCalendar`,
  and `ReadContacts` scopes decide access, and every call is auditable through
  the same MCP execution path.

Live provider OAuth, DAV discovery, recurring-event expansion, and richer
calendar editing remain production-hardening work. The important architectural
line is now in place: provider-specific PIM quirks stay behind provider gateways,
while Tapal exposes one calendar/contact model to the desktop app and local
agents.

## Phase 9 AI-Native Layer

Phase 9 adds AI-native behavior without introducing a Tapal cloud or a hidden
mutation path:

- `Tapal.Ai` owns the first AI service boundary. It depends on `IMailQueryService`
  and optional `IPersonalInformationService`, so summaries, priority scoring,
  follow-up detection, unsubscribe suggestions, and meeting prep are derived from
  the same local mail/calendar/contact state used by UI and MCP.
- The first connector is local-only: `LocalHeuristicTextConnector` produces
  deterministic summaries and reply-prep guidance, while `HashingEmbeddingGenerator`
  provides opt-in ephemeral local embeddings for analysis runs. No mail content is
  sent off-device.
- `AiMailboxIntelligenceService` exposes mailbox overviews, thread summaries, and
  workflows for summarize inbox, prepare reply, clean newsletters, extract tasks,
  meeting prep, and follow-up reminders. Workflows return `SuggestOnly` or
  `RequiresApproval`; they do not send, archive, delete, or queue drafts.
- The Avalonia shell has an AI section with local AI toggles, embedding opt-in,
  priority inbox, follow-up/unsubscribe/meeting panels, and workflow result cards.
  AI audit entries are visible beside user and MCP activity.
- MCP adds `ai_overview`, `ai_summarize_thread`, and `ai_workflow`. The new
  `UseAi` permission keeps AI access explicit. AI workflows can recommend cleanup
  or replies, but the actual mail action must still use existing MCP tools and
  their send/destructive policy checks.

The current implementation is intentionally local and deterministic. Real local
model runtimes, user-configured cloud LLM connectors, persisted semantic indexes,
and richer ranking are later hardening work, but the policy line is already set:
AI suggests by default; actions require Tapal approval.

## Phase 10 Release And Production Hardening

Phase 10 adds release discipline without pretending local development credentials
exist in the repository:

- `Tapal.Release` defines package targets for macOS arm64/x64, Windows x64, and
  Linux x64/arm64, including signing and notarization environment gates.
- `packaging/release-manifest.json` mirrors those targets for scripts and future
  CI packaging jobs.
- `scripts/package-tapal.sh` creates macOS `.app`/DMG artifacts and
  Windows/Linux Release publish directories for a channel/RID. Windows
  installer wrappers and Linux AppImage/deb/rpm wrappers remain release-roadmap
  work.
- `scripts/release-readiness.sh` runs restore, Release build, Release tests,
  formatting checks, and packaging-script syntax validation.
- Crash diagnostics are sanitized through `CrashDiagnosticsSanitizer`, which
  redacts mail content, message subjects/bodies, raw MIME, email addresses,
  tokens, secrets, and local user paths before events are retained.
- Release readiness, package targets, performance budgets, and security review
  controls remain developer diagnostics rather than normal user-facing mail UI.
- Keyboard-first basics are wired at the main window level: compose, search,
  refresh, delete, and send use the same commands as visible UI controls.
- Release docs cover packaging, update channels, performance budgets, security
  review, accessibility/keyboard expectations, and legacy MCP migration.

Actual macOS notarization and Windows signing remain credential-dependent
release operations. The codebase now knows exactly which gates are blocked when
those secrets are absent.

## Legacy Reference

The former `apple-mail-mcp` TypeScript repository is archived separately for
behavior-parity research. Its 27-tool catalog remains a compatibility baseline,
but no legacy source, dependency, or nested Git history is shipped in this
public App repository.
