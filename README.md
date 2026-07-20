# Tapal

Tapal is an open-source, local-first communication application built with
Avalonia and .NET. Mail is the first complete product mode; Chat, Calls,
Meetings, and Files are visible future modes in the shared communication shell.

Tapal is under active development and is **not production-ready**. The desktop
mail client has broad automated coverage. Android, iPhone, and iPad Release
hosts build and render adaptive shared views; the iOS host also has a tested
trim/AOT policy and simulator startup evidence. Native notifications, OAuth
handoff, complete mobile interaction and accessibility certification, signing,
store delivery, and real-device parity remain release blockers.

## Product Principles

- Local-first data, search, intelligence, and audit history.
- One provider-neutral behavior path for UI, background sync, and local agents.
- Explicit approval for send, destructive, and AI-assisted mutations.
- Calm progressive disclosure for people who need power without operational
  clutter.
- Shared capabilities across platforms with layouts adapted to space, input,
  accessibility, and operating-system conventions.

## Repository Architecture

The repository follows the same high-level clean layering used by the
Kanakkupilla application, while retaining Tapal's provider modules:

```text
Tapal.slnx
src/
  Tapal.Domain                 Provider-neutral models, contracts, policy
  Tapal.Application            Use-case boundary; depends only on Domain
  Tapal.Infrastructure         Runtime implementation aggregate
  Tapal.UI                     Shared Avalonia views and view models
  Tapal.Bootstrap              Dependency composition and MCP entry point
  Tapal.Platform.Desktop       macOS, Windows, and Linux host
  Tapal.Platform.Android       Android host
  Tapal.Platform.iOS           iPhone and iPadOS host
  Tapal.Data                   SQLite, FTS, encrypted local stores
  Tapal.Sync                   Sync and queued-operation engine
  Tapal.Ai                     Local-first intelligence and cleanup analysis
  Tapal.Mcp                    Scoped local-agent access
  Tapal.Platform               Platform contracts and desktop adapters
  Tapal.Providers.*            IMAP/SMTP, DAV, Gmail, Graph, OAuth adapters
  Tapal.Import.*               Apple Mail and Thunderbird import adapters
  Tapal.Release                Release, diagnostics, and security gates
tests/
  architecture/               Dependency and platform-host rules
  unit/                        Narrow behavior tests
  integration/                 Store, provider, sync, and MCP workflows
  contract/                    Stable product and protocol contracts
  ui/                          Shell, state, accessibility, and UX contracts
```

`Tapal.Domain` retains the historical `Tapal.Core.*` CLR namespaces for source
compatibility while the project boundary is migrated. `Tapal.UI` still contains
some concrete workflow services from the pre-extraction application; moving
those behind Application contracts is tracked architecture debt and must be
completed before a stable release.

## Current Capabilities

- Unified account, folder, message-list, reader, composer, search, rules,
  reminders, notifications, contacts, calendar, tasks, and attachment-memory
  surfaces.
- Cleaning Assistant grouping, preview, reversible batch bookkeeping,
  unsubscribe guidance, and provider-backed mail actions.
- Generic IMAP/SMTP/POP plus Gmail API, Microsoft Graph, CalDAV, and CardDAV
  implementation foundations.
- OAuth authorization-code and PKCE foundations with scoped secure token
  storage on certified desktop platforms.
- Encrypted SQLite/FTS local storage, raw MIME/blob storage, queued operation
  replay, offline behavior, and account-level sync health.
- Local-only summaries, prioritization, follow-up, cleanup, and meeting
  assistance with suggestion-first policy boundaries.
- Embedded MCP over stdio and loopback HTTP with per-client permissions,
  confirmation gates, rate limits, and audit events.
- A shared communication shell whose Global Command Bar owns mode switching,
  search, dynamic primary action, and collapse/restore controls for the Account
  Rail, Conversation List, Content Workspace, Context Rail, and Status Bar.

See [architecture.md](docs/architecture.md),
[communication-shell-implementation-status.md](docs/communication-shell-implementation-status.md),
and [public-readiness-status.md](docs/release/public-readiness-status.md).

## Build And Test

Install the .NET SDK pinned by `global.json` plus the Android and iOS workloads
required by the target hosts.

```bash
dotnet restore Tapal.slnx --disable-parallel
dotnet build Tapal.slnx --configuration Release --no-restore -m:1
dotnet test Tapal.slnx --configuration Release --no-build -m:1
bash scripts/check-format.sh
bash scripts/release-readiness.sh
```

Run the desktop host:

```bash
dotnet run --project src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj
```

The complete solution build includes Android and iOS AOT/link stages and can
take several minutes. Use focused projects during ordinary iteration:

```bash
dotnet build src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj --configuration Release
dotnet build src/Tapal.Platform.Android/Tapal.Platform.Android.csproj --configuration Release
dotnet build src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj --configuration Release
```

## Provider Development

Native Gmail and Microsoft sign-in require registered public-client IDs. Client
secrets are not used by the desktop PKCE flow.

```bash
export TAPAL_GMAIL_OAUTH_CLIENT_ID="your-google-desktop-client-id"
export TAPAL_MICROSOFT_OAUTH_CLIENT_ID="your-microsoft-public-client-id"
export TAPAL_MICROSOFT_OAUTH_TENANT="common"
```

Never commit provider credentials, test tokens, real mail, diagnostics bundles,
or signing material. Live-provider certification uses maintainer-controlled test
accounts outside this repository.

## Public Source Hygiene

This repository is the public App boundary. Private Server, Website, deployment,
requirements, research, release evidence, and legacy source are maintained in
separate repositories or workspace areas.

The public-safe Server skeleton contract is versioned at
`contracts/tapal-server.openapi.json` and guarded by App contract tests. It is
promoted by private workspace tooling; App never reads Server source or needs
the private workspace to build.

```bash
bash scripts/check-public-tree.sh
bash scripts/check-sensitive-content.sh
bash scripts/export-public-tree.sh /tmp/tapal-public-source
```

## Releases

Desktop packaging foundations are documented in
[packaging.md](docs/release/packaging.md). Current builds are development/alpha
artifacts. A production claim requires live-provider evidence, human and
assistive-technology certification, mobile native-service parity, performance
and soak evidence, trusted signing, notarization/store review, clean-device
installation, update/rollback, and support/legal readiness.

## Community

- [Contributing](CONTRIBUTING.md)
- [Security policy](SECURITY.md)
- [Supply-chain security](docs/security/supply-chain.md)
- [Support](SUPPORT.md)
- [Governance](GOVERNANCE.md)
- [Maintainers](MAINTAINERS.md)
- [Code of conduct](CODE_OF_CONDUCT.md)
- [License](LICENSE)
- [Notices](NOTICE)
