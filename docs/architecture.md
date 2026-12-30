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
- `Tapal.Platform.Desktop`: macOS, Windows, and Linux executable host. Linux
  source/development availability does not imply current release certification.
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
- `Tapal.Providers.*`: provider implementations for generic IMAP/SMTP/POP,
  Gmail, and Microsoft Graph, plus a CalDAV/CardDAV source foundation that is
  not yet registered as a production account route.
- `Tapal.Import.*`: local Apple Mail and Thunderbird migration services wired
  into Settings > Support > Import Mail for local imports.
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
- Provider profiles for iCloud, Yahoo, Fastmail, Zoho, Gmail-over-IMAP, and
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

Ordinary first launch does not seed a sample account. The Welcome/Home sample
walkthrough is in memory; older stored Sample Mail rows are preserved and
visibly scoped. An explicit `TAPAL_SMOKE_SEED_MAILBOX=1` developer path can
seed the active local store. Users start in Setup Assistant and add accounts
from the rail or Settings. Native credential/provider readiness remains
subject to the final provider and device gates.

## Phase 5 MCP Agent Access

`Tapal.Mcp` now owns the first real agent access layer:

- The catalog has 39 current entries, including 27 legacy compatibility
  names, with tool descriptors and JSON schemas. Discovery filters denied,
  unavailable-service and obsolete stub entries for each admitted client;
  `mail_bulk_delete` remains discoverable to a mail-read client for its explicit
  preview route, while destructive calls still need their separate policy gate.
  A listed tool remains a source capability, not provider certification.
- Stdio is hosted through the official C# `ModelContextProtocol` SDK, with
  `Tapal.App --mcp-stdio` as the helper command and `TAPAL_MCP_TOKEN` as the
  per-client launch secret.
- The alternate loopback HTTP endpoint is a bounded custom JSON-RPC
  compatibility transport for Tapal-specific clients. It is not presented as a
  conformant MCP 2025-06-18 Streamable HTTP server; its reported protocol version
  is not a client-compatibility certificate. The default SDK stdio route above
  remains distinct.
- Client registrations store only hashed tokens in the platform secret store.
  Tokens can be revoked, and each client has a named policy and request limit.
- Tool execution uses the same `IMailQueryService` and `IMailCommandService` as
  the UI. Read-only clients can list/read/search. Draft-only clients can prepare
  bounded save intents; first publication remains held until the original
  selected account can be securely bound. See the
  [draft publication contract](mcp-draft-publication.md). Send and destructive
  actions either execute, deny, or return
  `requires_confirmation` according to the in-app policy.
- MCP mail mutations enqueue the same provider-neutral operation payload records
  as the desktop UI, including provider message IDs and folder provider paths
  when they are available from the local store.
- The stdio and loopback hosts call the audit sink before returning a tool
  list; a failed audit call can prevent that list response. Tool execution has
  a separate audit path, and the Avalonia MCP panel exposes local activity.
  Audit durability and exact host behavior remain final validation gates.
- Tapal generates desktop host-config candidates for Codex Desktop/Terminal,
  Claude Code Desktop/Terminal, Antigravity 2.0/CLI, and LM Studio; Claude
  Desktop is included only on macOS, and mobile hosts expose no desktop targets.
  Unix and Windows token-bearing publication have guarded source paths, but current host
  launch and rollback acceptance is pending. Ollama Desktop and the `ollama`
  CLI remain bridge-required.
  The source-backed connection map and limits live in `docs/mcp-auto-connect.md`.

### Alternate loopback HTTP contract

The current endpoint accepts one JSON-RPC object per `POST` to
`http://<loopback-host>:<port>/mcp/`, with the trailing slash and no query.
Its implemented request methods are `initialize`, `ping`, `tools/list` and
`tools/call`; other methods return a JSON-RPC method error. It advertises only
tools. `initialize` reports `2025-06-18`, but this HTTP path does not negotiate
that version, require initialization before tool calls, or enforce
`MCP-Protocol-Version`. It does not establish a per-client protocol session or
reserve request IDs across HTTP calls. Reusing a request ID is not
duplicate-effect protection.

Accepted JSON-RPC notifications without an `id` have no tool effect and receive
an empty HTTP 202 response.
`notifications/initialized` does not make this HTTP path session-aware.
There is no server event stream, server-initiated request or event replay;
non-POST methods, including GET, receive HTTP 405. Optional SSE or session IDs
are not, by themselves, required to implement every Streamable HTTP server;
the missing lifecycle and version checks are separate limitations. See the
[MCP transport specification](https://modelcontextprotocol.io/specification/2025-06-18/basic/transports)
and [initialization lifecycle](https://modelcontextprotocol.io/specification/2025-06-18/basic/lifecycle).

The existing limits are a 1 MiB request body, JSON depth 64 and sixteen concurrent
processing slots. Cancellation is requested after thirty seconds; this is not
hard termination or an effect rollback. Loopback host and Origin checks remain
in place. ID-bearing requests require the registered
Bearer token and helper access; tools retain their existing per-client policy,
confirmation, rate and audit gates. These limits and gates do not certify an
HTTP MCP client. Use the default SDK stdio helper for the standard-client source
route; actual client, transport and shutdown validation remains pending.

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
  REPLY generator. MCP `mail_read` and `mail_calendar_invites` expose only
  complete, bounded plain-text ICS bodies in this source route; all
  attachment bytes remain uninspected and are reported as such. `mail_calendar_respond`
  requires exactly one active METHOD:REQUEST event, a source-listed attendee and
  a nonempty organizer, and holds an unverified source rather than preparing an
  iMIP reply draft from it. Local-account sender identity remains a separate gate.
- Apple Mail and Thunderbird import services are wired into Settings >
  Support > Import Mail. They import supported local messages, raw MIME,
  decoded attachments, and supported local rules into Tapal-owned stores
  without mutating source apps or provider mailboxes. Apple Mail account
  configuration and Envelope Index contents are not imported; Thunderbird
  provider identities/credentials are not imported, and configured mailbox
  roots outside a selected profile need an explicit approval path.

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
  iCloud, Yahoo, Fastmail, Zoho, Gmail-over-IMAP, Outlook-over-IMAP, and custom
  IMAP/SMTP setup all resolve into explicit user-actionable paths.
- `ProviderCapabilityMatrix` supplies coarse source capability descriptors
  to the Avalonia provider panel and MCP `mail_accounts`. It is not
  action-level provider certification; unsupported and unverified routes
  require explicit user-visible holds.

The product-owned production and design composition factories create the main
Gmail and Graph `HttpClient` transports with automatic redirects and cookie
storage disabled, using the providers' default HTTPS API roots. The public
`GmailHttpApiClient` and `GraphHttpMailClient` constructors also accept
caller-owned clients and alternate API roots for integrations and test fakes.
Their bearer request builders check that the resolved request remains within
the configured HTTP(S) directory root **before** attaching Authorization.
That check does not control a caller's opaque handler chain: redirected or
rewritten requests, cookies, and trust in an alternate service origin remain
the injecting caller's responsibility. The separate Gmail identity and photo
injection paths have the same caller-transport boundary; the photo request is
intentionally token-free. Only the Tapal-owned factory paths have the stated
no-auto-redirect/no-cookie transport policy. Live provider and handler proof
remains a release gate.

Interactive authorization-code/PKCE setup and token refresh now exist for the
supported native OAuth paths. Production credential readiness still requires
platform handoff and live-provider verification. Account removal also needs an
operation-bound credential cleanup protocol: the current secret-store methods
cannot conditionally delete one credential incarnation or prevent an in-flight
refresh from publishing a token after cleanup. A local token write alone does
not certify that cross-store removal has completed.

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
- `Tapal.Providers.Dav` adds CalDAV/CardDAV source foundations for reading
  calendar/address-book objects and a basic event write path. There is no
  production DI registration or UI account route, and its protocol, principal
  and recovery boundaries remain incomplete.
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

The current implementation is intentionally local and deterministic. Future
model execution belongs on the separate private Tapal Server or through a
supported OS-provided local-model API; the App does not own model weights or an
inference runtime. These adapters, persisted semantic indexes, and richer ranking
remain unfinished. Any Server request needs explicit consent to its disclosed
data path; AI-off behavior remains complete and no cloud switch is automatic.
AI suggests by default; actions require Tapal approval.

### Ava library integration

The accepted delivery direction is standalone Ava Rust → qualified compiled
libraries → Innvt Framework → Tapal, Aquavelle and Kanakkupilla. Ava owns its
Rust product, implementation and library builds; it does not need to consume
Framework/.NET or shared UI code. Framework owns one compatible binding,
native-asset/package loader and common integration. Tapal owns domain policy,
current request/source identity, consent and thin native adapters. Do not copy
the Rust engine or include Ava source directly in the App.

This integration remains pending. The current Bootstrap selects the deterministic
heuristic/hash services described above; the reviewed Framework capability
metadata/value-validation source is not an executing Ava loader or a qualified
compiled library. Actual artifacts need target/architecture/ABI/export/version
identities, immutable bytes/hash, dependency/legal/toolchain provenance and real
ownership, error, thread, callback, cancellation and destruction contracts.
Framework packaging and each actual App load/call/native journey require their
own validation. A source handoff or remote API alone is not binary delivery,
and a compiled subset does not establish complete Ava feature or platform parity.

Library distribution does not itself change the Server/OS model policy above,
enable model loading or grant a foreign tool domain permission. Keep the current
non-AI fallback and frozen interface compatibility until an actual supported
consumer slice is reviewed. Native build/load/call, error/cancellation/close and
package/device validation remain unfinished.

## Phase 10 Release And Production Hardening

Phase 10 adds release discipline without pretending local development credentials
exist in the repository:

- `Tapal.Release` defines current desktop package targets for macOS arm64/x64
  and Windows x64/ARM64, with signing and notarization environment gates. Linux
  x64/arm64 remain development publish targets outside release evaluation.
- `packaging/release-manifest.json` records the same current/development scope
  for scripts and future CI packaging jobs.
- `scripts/package-tapal.sh` creates macOS `.app`/DMG artifacts and
  Windows/Linux Release publish directories for a channel/RID. Windows
  installer wrappers remain in the current release roadmap; Linux
  AppImage/deb/rpm wrappers belong to a future Linux release decision.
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
