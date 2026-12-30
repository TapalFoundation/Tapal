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
  Tapal.Import.*            Active opt-in Apple Mail and Thunderbird import workflows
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
- A C compiler for Unix desktop builds (Xcode command-line tools on macOS or a
  target-matching Linux compiler); Windows desktop builds use native Windows APIs
- Android builds on macOS or Linux x86_64 need the Android workload, SDK, and
  installed NDK; iOS builds need a Mac, the iOS workload, and the selected
  Xcode SDK
- macOS for packaged app verification of the current `.app`/DMG artifacts

## First-Time Setup

```bash
bash scripts/bootstrap-owned-sdk.sh restore Tapal.Desktop.slnx --disable-parallel
dotnet build Tapal.Desktop.slnx --configuration Release --no-restore -m:1
dotnet test Tapal.Desktop.slnx --configuration Release --no-build -m:1
```

To run the desktop app locally:

```bash
bash scripts/bootstrap-owned-sdk.sh run --project src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj
```

For an isolated local run from a Bash shell:

```bash
TAPAL_HOME=/tmp/tapal-dev bash scripts/bootstrap-owned-sdk.sh run --project src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj
```

The bootstrap builds the isolated SQLitePCLRaw source package before host
restore, preserving its license and public-signing key. Generated feeds and
source/SDK-scoped caches live under `artifacts/packages/`; the user's NuGet cache
is left intact. Use Bash with `sha256sum` or `shasum`; Windows Git Bash also
provides path conversion. See [Build And Test](README.md#build-and-test).
Current source wiring has not yet been validated by a pack or build run.

## Development Loop

Use the smallest test that covers your change while iterating, then run the
broader gates before opening a pull request:

```bash
bash scripts/bootstrap-owned-sdk.sh test tests/unit/Tapal.UnitTests/Tapal.UnitTests.csproj
bash scripts/bootstrap-owned-sdk.sh test tests/ui/Tapal.UiTests/Tapal.UiTests.csproj
bash scripts/bootstrap-owned-sdk.sh test Tapal.Desktop.slnx
bash scripts/check-core.sh
```

The routine core check does not create a public export, because an interrupted
export must retain its reservation and possible orphan evidence. Use the fresh
parent exporter below; public-export CI checks it separately.

Run `bash scripts/release-readiness.sh` for the complete desktop, Android, and
iOS solution only on a Mac provisioned with the selected Xcode SDK and Android
SDK/NDK. Platform-specific source-shim requirements are in [README.md](README.md).
The Apple Mail and Thunderbird import commands are live opt-in workflows; read
[Apple Mail](docs/migration/apple-mail.md) and
[Thunderbird](docs/migration/thunderbird.md) migration guidance before changing
their source interpretation or rollback behavior.

Root NuGet dependency versions live in `Directory.Packages.props`; project files
should reference packages without inline `Version` attributes unless a future
exception is documented.

Before publishing or mirroring the repository publicly, run:

```bash
export_parent="$(mktemp -d "${TMPDIR:-/tmp}/tapal-public.XXXXXX")"
bash scripts/export-public-tree.sh "$export_parent/source"
bash scripts/check-public-tree.sh "$export_parent/source"
bash scripts/check-sensitive-content.sh "$export_parent/source"
```

That check is intentionally stricter than normal development readiness.
Review and commit every intended public path before export. The exporter
requires a clean Git working tree and a fresh empty parent for one operation.
It retains an exclusive declaration and checker scratch for read-only recovery;
do not reuse that parent or delete uncertain entries automatically. The
canonical parent must be owned by the current user and not writable by group or
others. Every canonical ancestor must be root- or user-owned and not writable
by group or others, except a root-owned sticky directory such as `/tmp`.
If `TMPDIR` is under an untrusted ancestor, choose a private parent under a
trusted path; the exporter reports the canonical destination. Linux and macOS
use no-replace publication; unsupported filesystems stop. It reads only
immutable blobs from the committed tree and writes a verified SHA-256 manifest
beside the exported directory. An interrupted publication may leave a sidecar
or staged tree for inspection. Same-user changes, ACL behavior, and post-return
path changes remain outside this admission. Ignored local development files
are not copied. The public-tree and sensitive-content checks inspect the
candidate for known private paths
and obvious credentials. A passing scan does not replace manual review of
tracked content or verification of the exact archive or mirror being published.

For an interrupted export, inspect the destination before deciding on recovery:

```bash
bash scripts/inspect-public-export.sh "$export_parent/source"
```

The inspector only reads the canonical destination, sidecar, and sibling artifact names; it never
deletes or resumes work. `reservation-declared-coherent-candidate` means
manifest and tree bytes agree under a matching declaration, not that the
claimed commit, public content, durability, or release is approved. A partial
declaration or undeclared private entry remains held. `tree-only` requires a
portable exporter-shaped inventory including both public checkers; its bytes
are unconfirmed. Inspection stops on oversized directory listings.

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
