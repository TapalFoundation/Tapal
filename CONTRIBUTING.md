# Contributing to Tapal

Thanks for your interest in Tapal. Tapal is a local-first, cross-platform
communication application whose first product mode is mail. It includes a
scoped local MCP control plane for user-approved agent workflows.

## Code of Conduct

By participating, you agree to follow the project
[Code of Conduct](CODE_OF_CONDUCT.md).

## Repository Map

```text
Tapal.slnx
src/
  Tapal.Domain              Domain models, provider contracts, policy
  Tapal.Application         Use-case boundary
  Tapal.Infrastructure      Runtime implementation aggregate
  Tapal.UI                  Shared Avalonia shell and view models
  Tapal.Bootstrap           Composition root
  Tapal.Platform.Desktop    macOS, Windows, and Linux host
  Tapal.Platform.Android    Android host
  Tapal.Platform.iOS        iPhone and iPadOS host
  Tapal.Data                SQLite/FTS local store and migrations
  Tapal.Mcp                 MCP server, loopback endpoint, tools, policy
  Tapal.Platform            OS integration contracts
  Tapal.Providers.*         IMAP/SMTP/POP, DAV, Gmail, Graph foundations
  Tapal.Import.*            Parked migration/import experiments
tests/
  architecture/
  unit/
  integration/
  contract/
  ui/
docs/
```

## Prerequisites

- .NET SDK matching `global.json`
- macOS, Windows, or Linux for normal desktop development
- Android and iOS .NET workloads for the corresponding platform hosts
- macOS for packaged app verification of the current `.app`/DMG artifacts

## First-Time Setup

```bash
dotnet restore Tapal.slnx --disable-parallel
dotnet build Tapal.slnx --configuration Release --no-restore -m:1
dotnet test Tapal.slnx --configuration Release --no-build -m:1
bash scripts/check-format.sh
```

To run the desktop app locally:

```bash
dotnet run --project src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj
```

For an isolated local run:

```bash
TAPAL_HOME=/tmp/tapal-dev dotnet run --project src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj
```

## Development Loop

Use the smallest test that covers your change while iterating, then run the
broader gates before opening a pull request:

```bash
dotnet test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj
dotnet test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj
dotnet test Tapal.slnx
bash scripts/release-readiness.sh
```

Root NuGet dependency versions live in `Directory.Packages.props`; project files
should reference packages without inline `Version` attributes unless a future
exception is documented.

Before publishing or mirroring the repository publicly, run:

```bash
bash scripts/export-public-tree.sh /tmp/tapal-public-source
bash scripts/check-public-tree.sh /tmp/tapal-public-source
bash scripts/check-sensitive-content.sh /tmp/tapal-public-source
```

That check is intentionally stricter than normal development readiness. It
fails if local assistant configs, personal mail artifacts, generated packages,
`node_modules`, `bin`, `obj`, or other publish-only exclusions are present.
The sensitive-content check also scans the candidate tree for obvious tokens,
private keys, and literal credential assignments. Exporting first lets local
development files stay in your working tree while the public source tree remains
clean.

## Pull Request Expectations

1. Open an issue first for large features, provider integrations, storage
   migrations, MCP policy changes, or user-visible workflow changes.
2. Keep pull requests focused. A small correctness fix with a regression test is
   better than a broad refactor.
3. Add or update tests for behavior changes. Provider queue payloads, MCP
   policy gates, first-run setup, storage migrations, and security-sensitive
   paths need direct coverage.
4. Update documentation when you change setup, provider behavior, MCP tools,
   packaging, privacy/security posture, or contributor workflow.
5. Run the relevant local gates and include the commands in the pull request.
6. Do not commit personal mail exports, local assistant configs, generated
   package artifacts, `bin/`, or `obj/` outputs.
7. Sign off commits with `git commit -s` to certify the Developer Certificate
   of Origin for your contribution.

GitHub issue forms are available for bugs, feature requests, and provider
integrations. The pull request template asks for privacy/safety review notes and
verification commands; please fill it in rather than replacing it with a terse
summary.

## Commit Style

Use concise, present-tense commit messages. Conventional Commit prefixes are
preferred:

```text
feat(mcp): add policy-gated calendar write tool
fix(onboarding): select imap fallback for gmail setup
docs(security): clarify local token handling
test(sync): cover queued draft replay payload
```

## Security-Sensitive Changes

Tapal mediates access to private mail, contacts, calendar data, and local agent
actions. Treat these areas as security-sensitive:

- MCP authentication, token storage, policy gates, rate limits, and audit
- queued send/draft/destructive operations
- provider credentials, OAuth tokens, app passwords, and secret storage
- MIME, HTML, attachment, invite, and remote-resource handling
- filesystem paths, importers, crash diagnostics, and logs

Do not include real mailbox content, personal addresses, tokens, or provider
secrets in issues, pull requests, fixtures, or screenshots.

## License

By contributing, you agree that your contributions are licensed under the
project's [Apache License 2.0](LICENSE), including its patent grant.
