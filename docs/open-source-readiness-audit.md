# Tapal Open Source Readiness Audit

Date: 2026-06-13

This audit captures the current state of the Tapal workspace after a repo-wide
code, documentation, packaging, test, and runtime pass. It is intended to be the
working map for taking the codebase forward as a public open-source project.

## Executive Summary

Tapal is no longer just the legacy Apple Mail MCP translator. The root project
is now a .NET/Avalonia local-first desktop email client with an embedded local
MCP control plane for AI agents. The architecture is coherent: provider-neutral
domain models, a local SQLite/FTS store, OS-backed secret storage, IMAP/SMTP/POP
sync, MCP policy gates, local AI suggestions, calendar/contact foundations, and
release hardening all exist in source and tests.

The codebase is mechanically healthy, but it is not yet ready to publish as-is.
The major correctness blockers fixed during this audit are MCP queued
send/draft replay payload mismatch, first-run account setup truthfulness,
composer no-account send/draft state, durable MCP audit persistence,
provider-neutral queued-operation payload enforcement, Gmail/Graph replay
adapters, provider-aware background sync dispatch with post-sync queued
operation replay, and native Gmail/Graph bearer-token provisioning through the
account provisioning contract. Runtime layout polish also now keeps companion
panels from overlaying mailbox empty states. The MCP panel now distinguishes the
full local-agent tool surface from the legacy compatibility surface. The
remaining main blockers are public-repo hygiene issues, stale local assistant
config, personal mail artifacts, generated outputs, and interactive OAuth
consent/token refresh.

## Verified Gates

The following checks were run from `/Users/jp/Organization/Tapal` unless noted.

| Area | Command | Result |
| --- | --- | --- |
| .NET build | `dotnet build Tapal.slnx --no-restore -c Release --nologo` | Passed, 0 warnings |
| .NET tests | `dotnet test Tapal.slnx --no-restore -c Release --nologo` | Passed, 98 tests |
| Release readiness | `bash scripts/release-readiness.sh` | Passed |
| Format check | `bash scripts/check-format.sh` | Passed |
| Public tree hygiene | `bash scripts/check-public-tree.sh` | Failed as expected; current workspace still contains private/generated publication blockers |
| Public tree export | `bash scripts/export-public-tree.sh /private/tmp/tapal-public-export-check-19` then `bash scripts/check-public-tree.sh /private/tmp/tapal-public-export-check-19` | Passed |
| Sensitive content scan | `bash scripts/check-sensitive-content.sh /private/tmp/tapal-public-export-check-19` | Passed |
| MCP stdio no-token smoke | `TAPAL_HOME=/private/tmp/tapal-mcp-no-token-run dotnet run --project src/Tapal.App/Tapal.App.csproj --configuration Release --no-build -- --mcp-stdio` | Passed; failed closed with exit code 2 |
| MCP stdio SDK-client smoke | Temporary MCP C# SDK client launched `Tapal.App --mcp-stdio` with an isolated token store | Passed; listed 33 tools including `mail_accounts` and `ai_workflow` |
| macOS DMG verifier | `bash scripts/verify-macos-dmg.sh artifacts/alpha/osx-arm64/Tapal-alpha-osx-arm64.dmg` | Passed, signing check skipped |
| Legacy TS typecheck | `npm run typecheck` in `apple-mail-mcp` | Passed |
| Legacy TS tests | `npm test` in `apple-mail-mcp` | Passed, 415 tests |
| Legacy TS production audit | `npm audit --omit=dev` in `apple-mail-mcp` | Passed, 0 vulnerabilities |
| Legacy TS full audit | `npm audit` in `apple-mail-mcp` | Passed, 0 vulnerabilities |
| .NET vulnerability audit | `dotnet list Tapal.slnx package --vulnerable --include-transitive` | Passed, 0 vulnerable packages |
| CI/dependency automation | `.github/workflows/ci.yml` and `.github/dependabot.yml` | Added; local syntax/format gates passed, remote runner not yet exercised |
| Contributor intake templates | `.github/ISSUE_TEMPLATE/*` and `.github/PULL_REQUEST_TEMPLATE.md` | Added; format gate passed |

All root shell scripts in `scripts/` are executable.

## Runtime Pass

The packaged macOS app was launched with an isolated temporary home:

```bash
TAPAL_HOME=/private/tmp/tapal-human-run artifacts/alpha/osx-arm64/Tapal.app/Contents/MacOS/Tapal.App
```

Observed behavior:

- First-run onboarding renders and walks through welcome, account, privacy,
  agent access, MCP, and finish steps.
- Opening the mailbox after skipped account setup produces a clean no-account
  shell with source list, toolbar, empty mailbox prompt, and right rail.
- Calendar, Contacts, AI, MCP, Audit, and Settings panels all render.
- AI empty-state workflow returns a useful "No matching mail was available."
  result.
- MCP panel reports the loopback server as started.
- Loopback listener binds to `127.0.0.1:17873`.
- A GET to `/mcp/` returns a method guidance error.
- A POST JSON-RPC request without a token returns
  `MCP client token is missing, invalid, or revoked.`
- Running `Tapal.App --mcp-stdio` with no `TAPAL_MCP_TOKEN` exits with code 2
  and prints `Tapal MCP token is missing, invalid, or revoked.`
- A temporary official MCP C# SDK `StdioClientTransport` probe seeded an
  isolated read-only client token, launched `Tapal.App --mcp-stdio`, completed
  MCP initialization, and listed 33 tools, including `mail_accounts` and
  `ai_workflow`.
- The app created only expected isolated runtime files: onboarding state,
  SQLite database/WAL files, and a local-development store key secret.

Runtime UX follow-up:

- Fixed after observation: the companion inspector now uses a reserved layout
  column instead of overlaying the reading pane and central empty states.
- Still needed: a checked-in positive MCP stdio smoke should be made stable
  before treating stdio runtime verification as fully automated. A generated
  helper was attempted during this pass, but first execution after temporary
  client project generation timed out while immediate external reruns passed.
  An internal retry and a process-level retry were also attempted, but retrying
  inside the same helper remained flaky. The helper was not kept as a
  contributor-facing script.

## Feature Map

### Root .NET Product

- `src/Tapal.Core`: provider-neutral mail, account, contacts, calendar, policy,
  content security, MIME parsing, iCalendar/iMIP parsing, deterministic mail
  categorization.
- `src/Tapal.Data`: SQLite/FTS schema, SQLCipher-capable initialization, local
  message/contact/calendar store, raw MIME and attachment blob storage,
  operation queue, checkpoints.
- `src/Tapal.Platform`: app paths, notifications, OS-backed secret storage
  abstractions, local-development platform services.
- `src/Tapal.App`: Avalonia shell, onboarding, mailbox UI, composer, calendar,
  contacts, AI, MCP, audit, settings, background sync, account setup.
- `src/Tapal.Mcp`: MCP tool catalog, C# SDK stdio host, loopback JSON-RPC HTTP
  endpoint, client registry, token hashing, policy gates, rate limiting, audit,
  config generation/installers.
- `src/Tapal.Providers.ImapSmtp`: MailKit/MimeKit IMAP, SMTP, POP gateways,
  provider profiles, sync, operation replay.
- `src/Tapal.Providers.Gmail`: native Gmail API client and sync foundations.
- `src/Tapal.Providers.Graph`: Microsoft Graph mail/PIM foundations.
- `src/Tapal.Providers.Dav`: CalDAV/CardDAV foundations.
- `src/Tapal.Ai`: local deterministic mailbox intelligence and optional
  ephemeral local embeddings.
- `src/Tapal.Release`: release targets, readiness policy, crash diagnostic
  sanitization, performance/security gates.
- `src/Tapal.Import.*`: Apple Mail and Thunderbird migration services wired into
  Settings > Diagnostics for local, provider-safe imports.

### Legacy TypeScript Reference

`apple-mail-mcp` remains a nested TypeScript monorepo and behavior reference for
the old Apple Mail MCP translator. It contains the historical 27-tool surface,
JXA Apple Mail scripts, integration guides, tests, and release docs. It should
be treated as compatibility reference unless the project explicitly chooses to
continue shipping it.

## High Priority Correctness Findings

### 1. MCP send and draft operation payload mismatch

Status: fixed on 2026-06-13.

Original evidence:

- `src/Tapal.Mcp/McpToolExecutor.cs` queued a private `OutboundMailRequest` for
  send/draft.
- `OutboundMailRequest` omitted attachments and was private to MCP executor.
- `src/Tapal.Providers.ImapSmtp/Sync/ImapSmtpSyncService.cs` deserialized queued
  send operations as `SendMailRequest` and draft operations as
  `SaveDraftOperation`.

Fix:

- Moved the shared queued mail operation payload records into
  `src/Tapal.Core/Domain/MailOperationPayloads.cs`.
- Updated MCP compose/reply/forward/calendar-response queueing to serialize
  `SendMailRequest` for send operations and `SaveDraftOperation` for draft
  operations.
- Kept provider protocol and app code consuming the same shared payload records.
- Added unit regression coverage for MCP draft and send payload shapes.

Verification:

- `dotnet test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj --no-restore -c Release --nologo`
  passed 54 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 2. Gmail and Outlook setup mixed native OAuth guidance with IMAP profile UI

Status: fixed on 2026-06-13.

Original evidence:

- `ProviderProfileResolver.Discover` returns native provider IDs `gmail` and
  `microsoft-graph` for Gmail and Microsoft domains.
- `OnboardingViewModel.ProviderOptions` contains only IMAP/SMTP
  `ProviderProfile` entries.
- `OnEmailAddressChanged` updates the recommendation from discovery, then tries
  to select a provider where `ProviderOptions.Id == discovery.Id`; this fails
  for `gmail` and `microsoft-graph`.
- Runtime observation: typing `person@gmail.com` produced Gmail OAuth guidance,
  but the form still showed iCloud Mail, iCloud IMAP/SMTP hosts, and
  AppPassword auth.

Original impact:

The first account setup path can mislead users into trying the wrong provider
settings. This is especially bad for open source because first-run credibility
depends on honest setup behavior.

Fix:

- `OnboardingViewModel` now resolves the current setup form profile separately
  from native OAuth discovery. Gmail and Outlook still recommend native OAuth,
  but the visible form selects `gmail-imap` or `outlook-imap` and says it is
  using IMAP/SMTP until native OAuth sign-in is wired in.
- Added a local `Custom IMAP/SMTP` setup option so unknown domains do not keep a
  stale previous provider selection.
- The first-run account setup step now exposes IMAP/SMTP host, port, and
  security fields when custom server entry is selected.
- Added UI regression coverage for Gmail, Outlook, GoDaddy, and custom-domain
  setup selection.

Verification:

- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 9. Native OAuth account provisioning stopped at discovery

Status: fixed for bearer-token provisioning on 2026-06-13.

Original evidence:

- `IAccountProvisioningService.ProvisionAsync` accepted a provider discovery
  result and secret, but returned a failure whenever native Gmail/Graph
  discovery had no IMAP/SMTP endpoints.
- App composition registered Gmail and Graph sync services for background sync,
  but `AccountSetupService` could not create native Gmail/Graph account
  configuration records.
- Native account profiles would have exposed empty IMAP/SMTP endpoint metadata
  if a native account record was created externally.

Original impact:

An OAuth service or future sign-in UI could obtain a bearer token, but the app
still had no supported service boundary for saving a native Gmail/Graph account
and running the first sync.

Fix:

- `AccountSetupService` now accepts Gmail and Microsoft Graph sync services.
- `ProvisionAsync` provisions exact native OAuth discoveries (`gmail` and
  `microsoft-graph`) when it receives an OAuth bearer token.
- Native provisioning saves the bearer token in the platform secret store,
  writes a native account configuration record, runs the first provider sync,
  and returns a connected `AccountProfile`.
- `AccountConfigurationStore.ToAccountProfile` now reports Gmail API and
  Microsoft Graph endpoint metadata and OAuth scopes for native accounts,
  instead of blank IMAP/SMTP placeholders.
- The first-run UI remains on the honest IMAP fallback flow until interactive
  OAuth consent and token refresh are implemented.

Verification:

- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 10. Companion inspector overlaid the reading pane

Status: fixed on 2026-06-13.

Original evidence:

- Runtime observation: opening wide companion panels such as Calendar could
  overlap or visually trap central mailbox empty-state text.
- `MainWindow.axaml` placed `CompanionInspector` in the reading-pane column with
  `Grid.ColumnSpan="2"`, a fixed width, and right alignment.

Original impact:

The app's first-run/no-account state could look cramped or broken when a user
opened secondary tools from the right rail. That weakens the desktop-client
polish expected from a public open-source release.

Fix:

- The mailbox workspace grid now reserves a dedicated `Auto` column for the
  companion inspector.
- The icon rail remains the far-right column, while Calendar/Contacts/AI/MCP/
  Audit/Settings panels push the reading pane instead of overlaying it.
- Added UI regression coverage that pins the reserved-column layout and prevents
  the old `Grid.ColumnSpan` overlay from returning.

Verification:

- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 3. Credential username auto-fill can get stuck after the first character

Status: fixed on 2026-06-13.

Original evidence:

- `OnEmailAddressChanged` sets `CredentialUserName = value` only while
  `CredentialUserName` is blank.
- During runtime typing, the username field became `p` after the first
  character of `person@gmail.com` and then stopped updating.

Original impact:

The default credential username becomes wrong for normal typing.

Fix:

- `OnboardingViewModel` now tracks whether the credential username was manually
  edited.
- The credential username follows the email address while the user is typing,
  then stops auto-syncing after a deliberate manual username edit.
- Clearing the username reenables email-address sync.
- Added UI regression coverage for the sync/manual-edit behavior.

Verification:

- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 4. Compose/send UX is late-failing instead of stateful

Status: fixed on 2026-06-13.

Original evidence:

- `MainWindowViewModel.SendAsync` checks for the first non-unified account and
  returns `"No account available for send"` if none exists.
- Runtime observation: with no account configured, the composer opened and Send
  was visible/enabled.

Original impact:

First-time users can hit a confusing action path before setup is complete.

Fix:

- Added explicit `CanQueueComposerOperation`, `HasSendIdentity`, blocked-state,
  and composer availability message properties to `MainWindowViewModel`.
- Gated `SendCommand` and `SaveDraftCommand` with the generated relay-command
  `CanExecute` path.
- The floating composer now shows "Add an account before sending or saving
  drafts." when there is no real account, and send/draft buttons are disabled.
- Added UI regression coverage for no-account composer state while preserving
  the seeded-account send queue test.

Verification:

- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 5. MCP audit was live-only

Status: fixed on 2026-06-13.

Original evidence:

- `IMcpAuditSink` was implemented by `InMemoryMcpAuditSink` in app
  composition.
- The Audit panel showed MCP activity for the current session, but those events
  were not retained across restart.

Original impact:

Agent access should be explainable after the fact. Losing MCP audit events at
restart weakens user trust and makes debugging policy decisions harder.

Fix:

- Added `AgentAuditEvent` and `IAgentAuditStore` to the core contracts.
- Added SQLite migration `0002_agent_audit_events` with timestamp indexing.
- Made `SqliteLocalMailStore` persist and list agent audit events.
- Added `PersistentMcpAuditSink`, which writes MCP audit events durably while
  preserving the recent in-memory snapshot and live UI event behavior.
- Wired app composition and design services to use the persistent sink.
- Made `MainWindowViewModel` load the latest persisted agent audit events on
  startup.

Verification:

- `dotnet test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj --no-restore -c Release --nologo`
  passed 54 tests.
- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 6. MCP panel overstated the frozen compatibility surface

Status: fixed on 2026-06-13.

Original evidence:

- `MainWindowViewModel` initialized MCP status with
  `"33 frozen compatibility tools"`.
- The docs and compatibility tests describe the historical legacy contract as
  27 tools, with contact and AI tools added later as extensions.

Original impact:

The MCP panel was technically overstating the frozen compatibility promise and
could confuse contributors about what must remain backward compatible.

Fix:

- Added explicit `LegacyCompatibilityToolCount` and `ExtensionToolCount`
  metadata to `McpToolCatalog`.
- Updated the MCP status panel copy to report the full local-agent tool count,
  the 27-tool legacy compatibility surface, and the extension count separately.
- Added contract and UI regression assertions so the surface description stays
  aligned with the catalog.

Verification:

- `dotnet test tests/contract/Tapal.ContractTests/Tapal.ContractTests.csproj --no-restore -c Release --nologo`
  passed 2 tests.
- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

### 7. Provider-neutral queued operations were under-enforced

Status: fixed for UI, MCP, IMAP, Gmail, and Graph replay on 2026-06-13.

Original evidence:

- The store persisted queued operations as untyped JSON strings.
- UI and IMAP had mostly aligned provider-neutral operation records, but MCP
  state tools still queued anonymous payloads such as `{ messageId, isRead }`.
- IMAP replay expects `SendMailRequest`, `SaveDraftOperation`,
  `MoveMailOperation`, `DeleteMailOperation`, `FlagMailOperation`,
  `MarkReadMailOperation`, and `ArchiveMailOperation`.
- Provider imports generated stable Tapal message IDs but did not persist the
  provider message IDs required for replaying remote read/flag/move/delete
  operations.
- Gmail and Graph replay originally consumed provider-specific queue payloads,
  so native OAuth account replay would not have understood rows produced by the
  provider-neutral app/MCP queue.

Original impact:

MCP state mutations could succeed locally, then fail later during provider
replay because the queued payload did not match the provider-neutral replay
contract. Local message IDs also were not enough for remote IMAP replay.

Fix:

- Added `ProviderNeutralMailOperationPayloads` as the single serializer and
  deserializer for the provider-neutral queue payload contract.
- Added optional `ProviderMessageId` to `MailMessageSummary` and SQLite
  migration `0003_message_provider_ids`.
- IMAP, Gmail, and Graph imports now retain provider message IDs in local
  summaries for future queue producers.
- UI send/draft/read/flag/archive/delete queue paths now serialize through the
  shared provider-neutral codec.
- MCP send/draft/read/flag/move/trash queue paths now serialize the same
  provider-neutral payload records as UI and IMAP replay.
- Gmail and Graph replay now translate provider-neutral queue rows into their
  provider-specific send/draft/read/flag/move/archive/delete API requests while
  preserving their existing provider-specific helper paths.
- Queue producers resolve the row/message folder provider path rather than
  relying on the currently selected UI folder.

Verification:

- `dotnet test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj --no-restore -c Release --nologo`
  passed 54 tests.
- `dotnet test tests/integration/Tapal.IntegrationTests/Tapal.IntegrationTests.csproj --no-restore -c Release --nologo`
  passed 17 tests.
- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.
- `bash scripts/check-format.sh` passed.
- `bash scripts/release-readiness.sh` passed.

### 8. Background sync was IMAP-only and did not replay queued provider work

Status: fixed for IMAP, Gmail, and Graph dispatch on 2026-06-13.

Original evidence:

- `BackgroundSyncCoordinator` only called `ImapSmtpSyncService.SyncAsync`.
- App composition registered IMAP/SMTP/POP gateways but did not register Gmail
  or Graph API clients/sync services for runtime dispatch.
- Queued operations were replayed by provider services, but the background
  coordinator did not run replay after sync.

Original impact:

Native Gmail/Graph account records could exist in configuration, but the app
runtime would still try to sync them through the IMAP path. Local UI/MCP actions
could also remain queued until an explicit provider replay path was invoked.

Fix:

- Registered Gmail and Microsoft Graph HTTP clients and sync services in app
  composition and design-time services.
- `BackgroundSyncCoordinator` now dispatches exact native OAuth profiles
  (`gmail` and `microsoft-graph`) to their native sync services.
- `gmail-imap` and `outlook-imap` fallback profiles intentionally remain on the
  IMAP/SMTP path.
- Background sync now replays queued operations after provider sync and marks
  health faulted when replay failures remain.
- The legacy `AccountSetupService.SyncConfiguredAccountsAsync` helper now
  delegates to the same provider-aware coordinator, so future callers cannot
  accidentally route native Gmail/Graph accounts through IMAP.
- Added UI-level regression coverage for Gmail and Graph native dispatch with
  provider-neutral queued operation replay.
- Added AccountSetupService regression coverage proving configured native Gmail
  sync uses the Gmail API path rather than IMAP.

Verification:

- `dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj --no-restore -c Release --nologo`
  passed 25 tests.
- `dotnet test Tapal.slnx --no-restore -c Release --nologo` passed 98 tests.

## Open Source Hygiene Findings

### Missing root governance files

Status: fixed on 2026-06-13.

Original evidence:

The root project had no top-level:

- `LICENSE`
- `CONTRIBUTING.md`
- `SECURITY.md`
- `CODE_OF_CONDUCT.md`
- `CHANGELOG.md`

These files exist inside `apple-mail-mcp`, but the new .NET root is now the
product center and needs its own public-facing governance files.

Fix:

- Added root `LICENSE` with Apache License 2.0, matching the existing legacy
  TypeScript package license.
- Added root `CONTRIBUTING.md`, `SECURITY.md`, `CODE_OF_CONDUCT.md`, and
  `CHANGELOG.md` tailored to the current .NET/Avalonia local-first mail client
  and MCP product.
- Added GitHub issue forms for bugs, feature requests, provider integrations,
  and private-security-report redirection, plus a pull request template with
  privacy/safety and verification prompts.

### Local assistant configs should not ship

The root contains local assistant config:

- `.mcp.json`
- `.codex/config.toml`
- `.claude/settings.local.json`

`/.mcp.json` and `/.codex/config.toml` point to a personal absolute path under
`/Users/jp/Email/apple-mail-mcp/...` and enable `ALLOW_SEND=true` for the old
Apple Mail MCP server. These should be removed, ignored, or replaced with
sanitized examples before publishing.

`scripts/check-public-tree.sh` flags these files in the working tree before a
public source handoff. `scripts/export-public-tree.sh` excludes them from a
clean public source export.

The root `.gitignore` now also ignores `.mcp.json`, `.codex/`, and `.claude/`
so these local assistant/client files are less likely to be staged by accident.

### Personal mail artifacts should not ship

The root contains:

- `sent_email_categorization.json`
- `delete_empty_ids.json`
- `delete_newsletter_ids.json`

They appear to contain real mail IDs, account domains, and subject samples. They
are listed in `.gitignore`, but should be removed from the public source tree.

### Generated output is large and noisy

The workspace includes generated build and package output:

- `artifacts/alpha/osx-arm64/...`
- many `bin/` and `obj/` directories under source/tests.

`.gitignore` excludes these paths, but a public tree should be pruned before
initial publication. The workspace was about 1.7 GB during inspection; most of
that is generated output.

`scripts/check-public-tree.sh` now summarizes these generated paths and fails
until they are absent. `scripts/export-public-tree.sh` creates a sanitized
copy outside the working tree and verifies it with the same checker.

### Nested Git metadata should not ship

The legacy `apple-mail-mcp/` folder is currently present as a nested Git
checkout. That is useful for local history inspection, but a public source
handoff should either publish it as ordinary source, make it an explicit
submodule, or remove it from the root. Hidden nested `.git` metadata should not
be copied into a public source artifact.

`scripts/check-public-tree.sh` now flags nested `.git` directories, including
`apple-mail-mcp/.git`, while still allowing a normal root repository `.git`
directory when the checker is run from a developer checkout.

### Public source export workflow

Status: fixed on 2026-06-13.

Fix:

- `scripts/check-public-tree.sh` now accepts an optional target root, so the
  same hygiene policy can validate either the working tree or an exported tree.
- `scripts/check-public-tree.sh` now flags nested `.git` directories as
  publication blockers.
- Added `scripts/export-public-tree.sh <destination-directory>`, which copies
  source to an empty directory outside the working tree while excluding local
  assistant configs, mail artifacts, generated outputs, dependency folders,
  build outputs, raw mail files, and nested `.git` directories.
- Made the root shell scripts executable and included the export script in the
  release-readiness syntax checks.
- Added `scripts/check-sensitive-content.sh`, which scans candidate source
  trees for obvious tokens, private keys, JWTs, cloud keys, and literal
  credential assignments without echoing matched values into logs.
- Wired the export workflow and CI to run the sensitive-content check on the
  candidate public source tree.

Verification:

- `bash scripts/export-public-tree.sh /private/tmp/tapal-public-export-check-19`
  created a clean source export and passed `check-public-tree` plus
  `check-sensitive-content`.
- `bash scripts/check-public-tree.sh /private/tmp/tapal-public-export-check-19`
  passed.
- `bash scripts/check-sensitive-content.sh /private/tmp/tapal-public-export-check-19`
  passed.
- `bash scripts/check-public-tree.sh` on the working tree still fails as
  expected because the local/private files, generated files, and
  `apple-mail-mcp/.git` nested metadata remain present.
- `bash scripts/check-format.sh` passed.
- `bash scripts/release-readiness.sh` passed.

### Root CI and dependency update automation were absent

Status: fixed on 2026-06-13.

Original evidence:

- The root contained no `.github/` workflows or Dependabot configuration.
- The release gates were documented as local scripts, but a public contributor
  could not rely on repository-hosted CI to run the same baseline checks.

Original impact:

Open-source contributors would have to discover and run the local gates
manually. Dependency drift in GitHub Actions, NuGet packages, and the nested
legacy npm package would also remain manual.

Fix:

- Added `.github/workflows/ci.yml`.
- The main .NET CI job checks public-tree hygiene before build output exists,
  then runs `scripts/release-readiness.sh`.
- A .NET platform smoke job runs restore/build/test on macOS and Windows so
  non-Linux desktop build issues are visible early.
- The legacy TypeScript job runs `npm ci --force`, `npm run typecheck`,
  `npm test`, and `npm audit` in `apple-mail-mcp`. The forced install is
  intentional because the legacy Apple Mail packages declare macOS-only package
  metadata, while Linux CI uses mocked JXA boundaries for typecheck/tests.
- Added `.github/dependabot.yml` for GitHub Actions, root NuGet dependencies,
  and the nested `apple-mail-mcp` npm package.
- Removed the duplicate `.github/workflows/dotnet-ci.yml` workflow by folding
  its platform coverage into the main CI workflow.

Verification:

- `bash scripts/check-format.sh` passed with the new YAML files included.
- `bash scripts/release-readiness.sh` passed locally.
- Remote GitHub Actions execution is still unverified until the repository is
  published or pushed to a GitHub remote.

### Build metadata and package versions were scattered

Status: fixed on 2026-06-13.

Original evidence:

- NuGet versions were repeated inline across app, provider, MCP, data, and test
  project files.
- `Directory.Build.props` advertised
  `0.3.0-production-grade` even though the release manifest, changelog, and
  packaging flow describe the current source as `0.3.0-alpha`.
- MCP JSON-RPC `initialize` reported server version `0.5.0-alpha`, which did
  not match `ProductionDefaults.ProductVersion` or `TapalReleasePlan`.

Original impact:

Open-source contributors would have to update package versions in multiple
project files, and consumers could see conflicting Tapal versions depending on
whether they read assembly metadata, release docs, or MCP server metadata.

Fix:

- Added `Directory.Packages.props` and enabled central package management for
  root .NET package versions.
- Removed inline `Version` attributes from root `PackageReference` items.
- Changed assembly `InformationalVersion` to `0.3.0-alpha`.
- Added `ProductionDefaults.ProductInformationalVersion` and made MCP
  `initialize` report that shared informational version.
- Added unit coverage asserting the MCP initialize response includes
  `0.3.0-alpha`.

Verification:

- `dotnet restore Tapal.slnx --disable-parallel` passed.
- `dotnet build Tapal.slnx --configuration Release --no-restore -m:1 --nologo`
  passed with 0 warnings.
- `dotnet test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj --configuration Release --no-build --nologo`
  passed 54 tests.
- `rg -n "PackageReference[^\\n]*Version=|0\\.5\\.0-alpha|production-grade" ...`
  found no remaining source/docs matches outside this historical audit entry.

### Windows and Linux package target metadata overpromised installers

Status: fixed on 2026-06-13.

Original evidence:

- `scripts/package-tapal.sh` creates macOS `.app`/DMG artifacts for macOS RIDs.
- For `win-x64`, `linux-x64`, and `linux-arm64`, the same script currently
  writes a Release publish directory and `PACKAGING-NOTES.txt`.
- `packaging/release-manifest.json`, `TapalReleasePlan.PackageTargets`, and
  `docs/release/packaging.md` described Windows as a signed MSIX/installer and
  Linux as AppImage/deb/rpm packages.

Original impact:

Public contributors could assume Windows and Linux installer wrappers already
exist, while the actual alpha packaging script only proves publish output for
those platforms.

Fix:

- Updated release manifest and `TapalReleasePlan` artifact descriptions to say
  Windows/Linux currently produce publish directories and that signed installer
  or AppImage/deb/rpm wrappers are pending.
- Updated packaging and architecture docs to match the script behavior.
- Updated release hardening tests so they preserve the future wrapper roadmap
  while asserting the current publish-directory reality.

Verification:

- `dotnet test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj --configuration Release --no-build --nologo`
  passed 54 tests after rebuilding.

### Stub and placeholder pass found legacy-documentation drift

Status: fixed for public-facing documentation on 2026-06-13.

Original evidence:

- A repository-wide scan for `TODO`, `FIXME`, `NotImplementedException`,
  `NotSupportedException`, `placeholder`, and `stub` found no production
  `.NET` `NotImplementedException` paths.
- The `.NET` hits were defensive provider queue guards for unsupported operation
  kinds and a defensive MCP fallback for unknown catalog entries.
- The nested legacy TypeScript `adapters-outlook` package still contains
  explicit `NotYetImplementedError` scaffolding.
- Legacy docs simultaneously said Outlook desktop adapters are out of scope and
  that Outlook adapters were coming next.

Original impact:

The active product path was not blocked by these stubs, but public contributors
could misread the nested TypeScript reference as a current Outlook desktop
implementation target.

Fix:

- Clarified `apple-mail-mcp/CONTRIBUTING.md`, `apple-mail-mcp/README.md`,
  `apple-mail-mcp/docs/architecture.md`, and
  `apple-mail-mcp/packages/server/package.json` so the legacy package is framed
  as the Apple Mail MCP reference and Microsoft mail is routed through the root
  .NET native Graph provider path.
- Added the Linux `npm ci --force` development instruction to legacy
  `CONTRIBUTING.md`, matching the legacy operations docs and root CI workflow.
- Updated the legacy handoff note to reflect that the Linux contributor
  documentation gap is closed.

Verification:

- `npm run typecheck` in `apple-mail-mcp` passed.
- `npm test` in `apple-mail-mcp` passed 415 tests.
- `npm audit` in `apple-mail-mcp` passed with 0 vulnerabilities.
- `bash scripts/check-format.sh` passed.

### Legacy dependency vulnerabilities

Status: fixed on 2026-06-13.

Original evidence:

`npm audit --omit=dev` in `apple-mail-mcp` found 7 production vulnerabilities:

- 2 high severity
- 5 moderate severity

Packages included `fast-uri`, `path-to-regexp`, `hono`, `@hono/node-server`,
`ip-address`, `express-rate-limit`, and `qs`. The audit reported that
`npm audit fix` is available.

Fix:

- Refreshed `apple-mail-mcp/package-lock.json` with patched transitive
  dependency versions.
- Updated the transitive release-tooling `npm` package to clear the remaining
  bundled dev-tooling advisories.
- Aligned the legacy package Node engine and docs with the current dependency
  floor: Node 22.14+ or 24.10+.

Verification:

- `npm run typecheck` in `apple-mail-mcp` passed.
- `npm test` in `apple-mail-mcp` passed 415 tests.
- `npm audit --omit=dev` in `apple-mail-mcp` passed with 0 vulnerabilities.
- `npm audit` in `apple-mail-mcp` passed with 0 vulnerabilities.

## Architectural Gaps

### Interactive OAuth sign-in and refresh are not app-integrated

The Gmail, Graph, and DAV provider projects contain meaningful sync/client code
and tests. The active UI/MCP/IMAP path now uses one provider-neutral
queued-operation payload contract, and Gmail/Graph replay can consume those
provider-neutral queue rows. `AppCompositionRoot` now registers Gmail and Graph
runtime services, and `BackgroundSyncCoordinator` dispatches exact native OAuth
profiles to those services while keeping IMAP fallback profiles on the IMAP
path. `IAccountProvisioningService` can now save native Gmail/Graph accounts
when an OAuth bearer token is already available. However, first-run account
creation still provisions IMAP/SMTP fallback profiles. Browser/device-code
OAuth sign-in, token refresh, provider selection UI, and the production auth
lifecycle remain integration work.

### MainWindowViewModel is too large

`MainWindowViewModel.cs` is the central orchestrator for onboarding, mailbox,
composer, calendar, contacts, AI, MCP, audit, settings, and release status. It
works, but it will slow down future development. Split it after correctness
fixes, not before.

## Recommended Implementation Order

1. Publish from a clean export made with `bash scripts/export-public-tree.sh`,
   not directly from the local working directory.
2. Run `bash scripts/check-public-tree.sh` on the candidate public source tree
   and publish only once it passes.
3. Run `bash scripts/check-sensitive-content.sh` on the candidate public source
   tree and manually review any findings before publication.
4. Add a stable checked-in positive MCP stdio smoke that launches
   `Tapal.App --mcp-stdio` with a temporary registered client and verifies the
   advertised tool surface through the official MCP SDK.
5. Wire interactive native OAuth sign-in, including browser/device-code account
   authorization, token refresh, provider selection UI, and production auth
   lifecycle handling.
6. Decide whether `apple-mail-mcp` is a vendored legacy reference, a submodule,
    or removed from the public root.
7. Split `MainWindowViewModel` into feature coordinators after the public
    correctness and hygiene blockers are addressed.

## Current Readiness Verdict

Tapal is a credible local-first mail client and MCP product foundation. The
core architecture, tests, docs, and packaging are stronger than a normal early
prototype. It should not be published directly from the working directory,
because the root still contains private/local material and generated output that
should not ship in a public source tree.

The verified export workflow can now produce a clean public source tree while
leaving the local development workspace intact.
