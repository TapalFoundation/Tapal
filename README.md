# Tapal

Tapal is becoming a standalone, cross-platform desktop email client built with
Avalonia and .NET. It keeps the original promise of the TypeScript MCP server:
local agents such as Codex, Claude Code, Claude Desktop, Antigravity, LM Studio,
and others can
read, search, draft, and organize mail through a controlled local MCP surface.

The old Apple Mail MCP implementation remains in `apple-mail-mcp/` as reference
material while the product center moves to the .NET solution in this directory.

## Product Direction

- Runtime: pure C#/.NET, not a Node backend wrapper.
- UI: Avalonia desktop app for macOS, Windows, and Linux.
- Store: local SQLite/FTS-backed mail store.
- Provider model: generic IMAP/SMTP/POP first, then Gmail API and Microsoft Graph.
- MCP: embedded local server with per-client policy and audit logging.
- Privacy: no Tapal-operated cloud between the user and any mail provider.

## Repository Layout

```text
Tapal.slnx
Directory.Build.props       Shared .NET build and assembly metadata
Directory.Packages.props    Central NuGet package versions
src/
  Tapal.Ai                  Local-first mailbox intelligence and AI workflows
  Tapal.App                 Avalonia desktop shell
  Tapal.Core                Domain models, provider contracts, agent policy
  Tapal.Data                SQLite/FTS local store
  Tapal.Release             Packaging gates, crash diagnostics, security review
  Tapal.Sync                Sync engine contracts
  Tapal.Mcp                 MCP SDK stdio, loopback HTTP, policy, audit, tools
  Tapal.Platform            OS integration contracts
  Tapal.Providers.*         IMAP/SMTP/POP, DAV, Gmail, and Microsoft Graph providers
  Tapal.Import.*            Local Apple Mail and Thunderbird migration services
tests/
  unit/
  integration/
  contract/
  ui/
apple-mail-mcp/             Legacy TypeScript MCP server/reference implementation
```

## Current Implementation Slice

This repo currently contains the Phase 0-10 foundation:

- .NET solution and Avalonia MVVM app shell.
- Centralized NuGet dependency versions in `Directory.Packages.props`.
- Provider-neutral domain model and core service contracts.
- SQLite-backed local store with migrations, WAL, SQLCipher-capable initialization,
  FTS search, raw MIME/blob storage, and queued operations.
- Generic IMAP/SMTP/POP provider baseline using MailKit/MimeKit, including
  provider profiles, folder normalization, IMAP sync, POP support, SMTP send,
  draft/move/delete/flag/read/archive/restore queued operation replay, and retry
  bookkeeping.
- Store-backed Avalonia mail workspace with account/folder navigation, unified
  inbox, search, message reading, sanitized HTML display, attachments, compose,
  reply/reply-all/forward, draft/save-send queue actions, bulk selection,
  archive/delete confirmation, undo, onboarding, settings, and audit log.
- Embedded MCP access with the official C# SDK for stdio, a local loopback HTTP
  JSON-RPC endpoint, per-client tokens, read/draft/send/destructive policy
  gates, rate limits, audit events, and automatic config installers for Codex
  Desktop/Terminal, Claude Code Desktop/Terminal, Claude Desktop, Antigravity
  2.0/CLI, and LM Studio. Ollama is marked bridge-required because it is a model
  runtime rather than a native MCP host. See `docs/mcp-auto-connect.md`.
- Deterministic legacy triage/categorization rules, safe bulk-cleanup previews,
  and iMIP calendar invite parsing/reply generation.
- Native Gmail API and Microsoft Graph provider foundations with label/category
  sync, thread/conversation mapping, message body and attachment import,
  queued send/draft/read/flag/archive/delete replay, and rate-limit error
  surfacing behind gateway interfaces and refresh-aware HTTP clients.
- Native desktop OAuth authorization for Gmail and Microsoft using authorization
  code + PKCE, a bounded loopback callback, secure access/refresh-token storage,
  token rotation, reconnect, and revocation semantics. Normal onboarding opens
  the provider browser page and never asks users to paste bearer tokens.
- Hardened provider setup matrix covering Gmail, Microsoft, iCloud, Yahoo,
  Fastmail, generic IMAP/SMTP, and current-version POP status, surfaced in both
  the Avalonia provider panel and MCP account metadata.
- Unified contacts and calendar storage in the same local SQLite source of
  truth, including contact-card message history counts, recipient autocomplete,
  upcoming-event queries, and create/delete calendar operations.
- CalDAV/CardDAV sync foundations plus native Gmail and Microsoft Graph
  personal-information sync gateways, so provider calendar/contact data lands in
  the same UI and MCP service layer as mail.
- Avalonia Calendar and Contacts sections with event lists, local event
  create/update/delete, contact search, and recipient suggestions.
- MCP calendar/contact tools backed by the personal-information service with
  read/modify calendar and read-contact policy gates plus audit coverage.
- Local-first AI layer with mailbox digests, featured thread summaries, priority
  inbox scoring, follow-up detection, unsubscribe suggestions, meeting
  extraction, and opt-in ephemeral local embeddings.
- Avalonia AI section for local analysis toggles and suggestion-only workflows:
  summarize inbox, prepare replies, clean newsletters, extract tasks, meeting
  prep, and follow-up reminders.
- MCP AI tools for local agents: `ai_overview`, `ai_summarize_thread`, and
  `ai_workflow`, guarded by `UseAi` and read-mail policy. AI workflows suggest by
  default; any mail mutation remains behind the normal Tapal action policies.
- Release hardening foundations: package target manifest for macOS, Windows,
  and Linux; alpha/beta/stable channel policy; packaging and readiness scripts;
  CI for the .NET product and legacy TypeScript reference; Dependabot coverage;
  crash diagnostic sanitization that redacts mail content, addresses, tokens,
  raw MIME, and local user paths; performance budgets; security review gates;
  accessibility/keyboard baseline; migration guides for the legacy TypeScript
  MCP server; and first-pass local Apple Mail/Thunderbird migration paths for
  messages, attachments, contacts where supported, and safe local rule import.
- Sync, platform, import, and provider project boundaries.
- Frozen 27-tool MCP compatibility catalog from the legacy server, extended with
  Phase 8 contact tools and Phase 9 AI tools.
- Tests proving the product pivot, MCP catalog, loopback policy, provider sequence,
  local store behavior, provider sync/replay behavior, native provider behavior,
  personal-information sync, 50k-message ingestion/search, MCP policy
  enforcement, automatic MCP config installation, AI suggestion boundaries,
  invite parsing, and shell view model behavior, plus release gate and
  crash-sanitization behavior.

## Development

```bash
dotnet restore Tapal.slnx
dotnet build Tapal.slnx
dotnet test Tapal.slnx
bash scripts/check-format.sh
bash scripts/release-readiness.sh
bash scripts/export-public-tree.sh /tmp/tapal-public-source
bash scripts/check-sensitive-content.sh /tmp/tapal-public-source
bash scripts/package-tapal.sh alpha osx-arm64
dotnet run --project src/Tapal.App/Tapal.App.csproj
```

Native provider sign-in requires registered desktop OAuth client IDs. Client
secrets are not used by this public-client PKCE flow:

```bash
export TAPAL_GMAIL_OAUTH_CLIENT_ID="your-google-desktop-client-id"
export TAPAL_MICROSOFT_OAUTH_CLIENT_ID="your-microsoft-public-client-id"
# Optional: common, organizations, consumers, or a tenant GUID.
export TAPAL_MICROSOFT_OAUTH_TENANT="common"
```

Release builds must receive approved production client IDs through the release
environment and complete each provider's consent/publisher verification. Do not
commit provider credentials, test tokens, or user mail data.

The current foundation targets `.NET 10` and the newest available Avalonia
11.3.x package line. Avalonia 12 docs/templates exist, but NuGet currently
resolves the stable desktop packages to 11.3.x.

Release packaging scripts produce unsigned publish output unless platform
signing credentials are present. See `docs/release/packaging.md`.
Current alpha release notes, migration notes, known limitations, and provider
certification status live in
`docs/release/0.3.0-alpha-release-notes.md`.
Encrypted-mail behavior and the S/MIME/OpenPGP roadmap are documented in
`docs/release/encrypted-mail.md`.
Use `scripts/export-public-tree.sh` before public mirroring so local assistant
configs, generated output, and mail artifacts are excluded from the source tree.
The export also runs a conservative sensitive-content scan for obvious tokens,
private keys, and literal credential assignments. The GitHub Actions workflow
runs from a sanitized public export first, then runs the same release-readiness
gate used locally inside that exported tree.

The canonical production execution roadmap lives in
`docs/tapal-production-execution-plan.md`. Treat it as the source of truth for
what must be completed before Tapal can be called production-ready. The older
`docs/production-readiness-plan.md` and its JSON phase ledger remain supporting
historical/status evidence and must defer to the canonical plan when they
conflict.

## Contributing and Security

- Contributions: see `CONTRIBUTING.md`.
- Bugs, features, providers, and pull requests use the templates in `.github/`
  so privacy, security, and verification context stays visible.
- Security reports: see `SECURITY.md`; do not open public issues for
  vulnerabilities.
- Conduct: see `CODE_OF_CONDUCT.md`.
- License: Apache License 2.0, see `LICENSE`.
- Release notes: see `CHANGELOG.md`.
