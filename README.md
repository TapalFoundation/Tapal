# Tapal

Tapal is the product of the independent Tapal organization. It is an open-source,
local-first communication application built with Avalonia and .NET. Mail is the
first implemented product mode; Chat, Calls, Meetings, and Files are visible
future modes in the shared communication shell.

Tapal is under active development and is **not production-ready**. At earlier
dated checkpoints, the desktop mail client had broad automated coverage and
Android, iPhone, and iPad Release hosts built and rendered adaptive shared
views; the iOS host also had tested trim/AOT policy and simulator startup
evidence. Native notification parity, interruption handling, OAuth handoff,
mobile interaction and accessibility certification, signing, store delivery,
and real-device parity remain release blockers.

The current production release plan covers macOS, Windows, Android
phone/tablet, iPhone, and iPad. Linux desktop source and local publish paths
remain available for development; a Linux release needs a separate scope and
certification decision.

Those checkpoint results do not certify the current working tree, which awaits
final desktop and mobile validation; see
[public readiness status](docs/release/public-readiness-status.md) for scope.

## Product Principles

- Permanently free, open-source App and accepted baseline client features.
- Local-first data, search, deterministic assistance, and audit history.
- A separate private ASP.NET Core gateway for capabilities that need Tapal Server; App communication uses versioned HTTP contracts, while App builds remain independent of private Server source.
- AI model inference on Tapal Server or through OS-provided local-model APIs; the App must not host model weights or an inference runtime.
- Reuse standalone Ava Rust capabilities through qualified compiled libraries and one Innvt Framework binding/package layer; this [integration is pending](docs/architecture.md#ava-library-integration), with no direct Ava source dependency or implied model execution.
- Direct provider connections and browser handoffs with clear account, data-path, and external-charge disclosure.
- One provider-neutral behavior path for UI, background sync, and authorized agent access.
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
  Tapal.Ai                     Deterministic analysis; planned Server/OS AI adapters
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
  unsubscribe guidance, and provider-backed mail-action paths; live action-level
  provider certification remains open.
- Generic IMAP/SMTP/POP plus Gmail API, Microsoft Graph, CalDAV, and CardDAV
  implementation foundations.
- OAuth authorization-code and PKCE foundations with scoped secure desktop
  token-storage paths; desktop security and release certification remain open.
- Encrypted SQLite/FTS local storage, raw MIME/blob storage, queued operation
  replay, offline behavior, and account-level sync health.
- Deterministic local summary, prioritization, follow-up, cleanup, and meeting
  assistance foundations with suggestion-first policy boundaries.
- MCP through the official C# SDK stdio host, plus a separate bounded custom
  loopback JSON-RPC compatibility transport, with per-client permissions,
  confirmation gates, rate limits, and audit events. See the
  [transport contract](docs/architecture.md#alternate-loopback-http-contract)
  before connecting an HTTP client.
- A shared communication shell whose Global Command Bar owns mode switching,
  search, dynamic primary action, and collapse/restore controls for the Account
  Rail, Conversation List, Content Workspace, Context Rail, and Status Bar.

The Server gateway and OS-model routes are not implemented or certified in the
current App. Its checked-in Server contract (`contracts/tapal-server.openapi.json`)
mirrors the promoted private Server OpenAPI surface (`/api/version` and the
unconfigured text-transform capability/transform schemas), while the App still
has no actual Server runtime caller. Existing local-model registration screens
and saved path references are legacy foundations awaiting the new policy; they
do not authorize App-owned inference or a model-content backup. Preserve users'
historical configuration as unresolved data while the Server/OS preference and
caller changes are implemented. Server hosting, identity, costs and final
release approval remain separate work.

See [architecture.md](docs/architecture.md),
[communication-shell-implementation-status.md](docs/communication-shell-implementation-status.md),
and [public-readiness-status.md](docs/release/public-readiness-status.md).

## Build And Test

Install the .NET SDK pinned by `global.json` plus the Android and iOS workloads
required by the target hosts.

Local-import source admission also builds an application-owned C shim for Unix
hosts. macOS/iOS need the selected Xcode SDK and command-line tools; Linux needs
a target-matching C compiler. Android needs an installed NDK with API 31 compiler
wrappers, resolved by the workload or supplied as `TapalSourceAndroidNdkDirectory`.
The Android source shim supports macOS and Linux x86_64 build hosts; other
Linux architectures are not admitted by its NDK compiler selection.
The shim targets do not download toolchains. The ordinary existing local-import
path uses native Windows APIs and does not build this C library. The selected
new encrypted historical-recovery/helper and shared native-producer paths do
not yet have a Windows implementation; those paths remain pending.

Unix native builds run on macOS/Linux hosts. Linux cross-architecture builds need
`TapalSourceCompiler` and `TapalSourceSysroot`; cross-OS native compilation is not
implicit. The iOS archive is linked into the app, Android libraries are packaged
per ABI, and desktop app/test hosts copy the shared library to output and publish
directories. See [native build targets](build/Tapal.SourceNative.targets).
Compilation, native loading and packaging acceptance for this new source-admission
integration remain pending; earlier test results do not cover it.

Verify contributor-visible readiness and status projections against the single
workspace checklist without modifying code:

```bash
bash scripts/check-production-readiness-plan.sh
bash scripts/check-canonical-product-status.sh
```

The canonical Framework/Core/provider source graph is installed. Packages and
native outputs are still unproduced or unverified for this composition; source
admission does not establish a working release. Supply a trusted Framework
checkout with `INNVT_FRAMEWORK_ROOT`, or the included checkout recognized by the
shared selector. Public source distribution and hosted CI provisioning remain
pending. The generic Framework tooling has a Windows source strategy, while
Tapal's selected encrypted helper still refuses Windows native activation.

Each named preset gives host data to one shared prepared phase. It prepares the
isolated Core/feed/cache once and keeps that tuple across its ordered commands.
There is no repack between restore and no-restore build/test/format/package
steps. A receipt cannot authorize arbitrary later SDK commands after release
of the phase's locks. The older six-command wrapper remains supported, but
separate invocations must not be treated as one matched preparation.

For example, on a supported Linux x64 host with a genuine matching native
producer run and the selected SDK/compiler already installed:

```bash
export TAPAL_DESKTOP_RID=linux-x64
export TAPAL_DESKTOP_NATIVE_ROOT=/absolute/path/to/the/actual/native/producer/run
bash scripts/tapal-sdk-phase.sh desktop-quality
bash scripts/tapal-sdk-phase.sh vulnerabilities
```

`desktop-quality` retains restore/build/test and .NET formatter verification;
`vulnerabilities` retains its own restore and real package-list JSON checks.
Provider filters and production-scale opt-in stay in their existing callers.
The thin Tapal adapter maps native operands once and delegates generic command
grammar, SDK selection, caches, locks and process custody to Framework.

The complete `Tapal.slnx` includes Android and iOS AOT/link stages. The
`scripts/release-readiness.sh` source gate needs the selected Mac/Xcode,
Android SDK/NDK and matching workloads plus each genuine producer run. Mobile
presets prepare workloads before restore/build inside that same phase:

```bash
bash scripts/tapal-sdk-phase.sh desktop-host
bash scripts/tapal-sdk-phase.sh android
bash scripts/tapal-sdk-phase.sh ios
```

Those commands also need the documented adapter inputs: explicit target RID,
absolute native RUNROOT, Android API/NDK or the existing iOS 15 minimum, and
the selected macOS helper minimum where relevant. An example path is not a
download, approved native artifact or compatibility proof. CI callers retain
diagnostics, trim and 16 KiB checks against the real evaluated target outputs;
Framework owns one generic emitter and receipt reader, with host names/types
as data. No shipping binary path is constructed from a configuration guess.

Packaging uses one `desktop-publish` restore/publish phase and an explicit
isolated PublishDir. `TAPAL_PACKAGE_NO_RESTORE=1` is refused because an external
earlier preparation cannot prove its assets still match. Alpha build reuse
requires a genuine self-contained Release/RID `desktop-package-build` receipt
in `TAPAL_PACKAGE_PHASE_RECEIPT`, in addition to the existing binary/native
checks. Beta/stable signing, notarization, package notices and stage rollback
are unchanged. The macOS package's advertised 13/native engine 14 minimum
mismatch and patched Avalonia-native source/version selection remain pending.

Typed workload, package-audit and format families are supported by the phase;
raw `workload`, `list`, `format`, `run`, EF and tool-manager forwarding is not.
Run/tool/EF source dispatch needs its own genuine supported caller research.
Shared source/toolchain provisioning, all actual SDK/compiler/native/provider
execution, public release distribution and platform compatibility stay open.

The Android source shim currently builds on macOS or Linux x86_64; the iOS
archive builds on macOS. Final SDK execution, module/provider ABI and loading,
matched build and process-test outputs, APK alignment, native packaging and
release delivery remain unverified for this source cutover. Earlier checkpoint
results do not certify this composition.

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

This repository is the public App boundary. The public showcase Website
(`TapalFoundation/Tapal-Website`), strictly private Server (`TapalFoundation/Tapal-Server`)
and Tools (`TapalFoundation/Tapal-Tools`), deployment, requirements, research,
release evidence, and legacy source are maintained in separate repositories or
workspace areas.

The public-safe current Server bootstrap contract is versioned at
`contracts/tapal-server.openapi.json` and guarded by App contract tests. It is
promoted by private workspace tooling; App never reads Server source or needs
the private workspace to build.

```bash
bash scripts/check-public-tree.sh
bash scripts/check-sensitive-content.sh
export_parent="$(mktemp -d "${TMPDIR:-/tmp}/tapal-public.XXXXXX")"
bash scripts/export-public-tree.sh "$export_parent/source"
```

The export requires a clean committed Git tree and a fresh, empty parent; it
keeps that parent's exclusive `.innvt-public-active` declaration and declared
checker scratch for read-only recovery review. Do not reuse the parent or
delete its entries automatically after a failure. Its canonical immediate
parent must be owned by the current user and not writable by group or others.
Every canonical ancestor must be
root- or user-owned and not writable by group or others, except a root-owned
sticky directory such as `/tmp`. A `TMPDIR` under an untrusted ancestor is
rejected; use a private release parent under a trusted path instead. The
exporter reports the canonical destination path. Mixed-origin materialization
currently requires Linux with the retained-directory process port. macOS
materialization remains pending; read-only inspection remains available there.
Publication uses no-replace operations; unsupported filesystems stop.
It reads the commit's regular-file blobs, rejects unsafe or ambiguous paths,
verifies every exported file against a SHA-256 manifest beside the output tree,
and runs public-tree and sensitive-content checks from the committed checker
bytes. An interrupted publication can leave a manifest or staged tree for
inspection. These path checks do not establish hostile same-user, ACL, or
post-return immutability. A final public release still needs manual tracked
content review and verification of the exact archive or mirror being published.

Use `bash scripts/inspect-public-export.sh <destination-directory>` to inspect
an interrupted local publication without modifying it. Its strongest result is
`reservation-declared-coherent-candidate`, a complete manifest/tree byte match
under a matching declaration, not release approval or a durable journal proof.
A partial reservation is held as `reservation-incomplete`; private names without
a matching reservation are `unattributed-artifact`. For original protocol1,
`tree-only` requires its portable inventory and both original checkers. In
protocol2 it observes only an owner-private root; it does not certify an
unmanifested bundle or file bytes. Oversized directory listings
stop inspection instead of producing a classification.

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
- [Privacy statement](PRIVACY.md)
- [Supply-chain security](docs/security/supply-chain.md)
- [Support](SUPPORT.md)
- [Governance](GOVERNANCE.md)
- [Maintainers](MAINTAINERS.md)
- [Code of conduct](CODE_OF_CONDUCT.md)
- [License](LICENSE)
- [Notices](NOTICE)

### Included Framework source

The public-source bundle contains `App/` and `Dependencies/InnvtFramework/`.
Run App build/readiness commands from `App/`; `build/Tapal.Framework.props`
selects the included Framework before the organization fallback and preserves
an explicit `InnvtFrameworkRoot`. A present incomplete included dependency
fails its real imports. No missing dependency is downloaded implicitly.

`scripts/public-source.json` binds the maintainer-approved Framework inventory
and shared tooling. The exporter reads committed clean App blobs and the exact
approved non-Git Framework files through the shared public-source owner. CI
requires that approved Framework tree at `INNVT_FRAMEWORK_PUBLIC_SOURCE_ROOT`;
it cannot manufacture a remote or source approval when the input is missing.
A hosted App-only checkout does not currently acquire this dependency: provide
the exact approved local tree before SDK/export steps. A future public carrier
needs its own provenance, immutable byte/identity checks and source approval;
setting a path variable alone does not deliver source bytes.
Old export reservations remain read-only inspectable. New mixed-origin bundles
use a separate protocol and preserve private preparation and uncertain cleanup.
A coherent inspector result is a byte/structure observation, with no release
approval. Source, package, native and final runtime gates remain separate.
