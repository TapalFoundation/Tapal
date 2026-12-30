# Repository Structure

Tapal's public App repository uses the same high-level organization as the
Kanakkupilla application: Domain, Application, Infrastructure, UI, and thin
platform hosts, with tests that mirror the architecture. Tapal keeps additional
provider, sync, data, AI, MCP, import, and release projects because those are
independent implementation modules in the mail product.

## Dependency Direction

```text
Platform hosts -> Bootstrap -> UI
             \-> Infrastructure -> Application -> Domain

Provider/Data/Sync/AI/MCP modules -> Domain contracts
Infrastructure -> implementation modules
```

- Domain references only the selected `Innvt.Framework.Core` and
  `Innvt.Framework.Chat.Abstractions` contracts plus the BCL-only
  `Innvt.Framework.Calendar.Core` civil calculations. It does not reference
  application implementation, UI, provider or executable host projects.
- Application references only Domain.
- Infrastructure never references UI or executable hosts.
- UI never references executable hosts.
- Desktop, Android, and iOS hosts reference shared layers and contain no
  business rules.
- The iOS host targets both iPhone and iPad through `UIDeviceFamily`.
- `App.axaml.cs` attaches the same shared root through desktop and single-view
  Avalonia lifetimes.
- CI enables SDK analyzers, treats new warnings as errors, verifies `dotnet
  format`, and exempts only documented mobile trimming debt and
  an unavailable vulnerability-feed warning.

## Transitional Debt

The extracted UI still owns concrete workflow services and references several
implementation projects directly. This predates the repository split. New
features must enter through Domain/Application contracts; existing direct UI
edges will move into Infrastructure or dedicated adapters incrementally. A
stable release requires this list to be eliminated or explicitly accepted by a
public architecture decision.

Platform hosts currently share the desktop service composition. Android and
iOS secure-storage and notification foundations exist, but OAuth browser
callback handling, interruption recovery, file-handoff breadth, and
accessibility certification remain open before the hosts can be called
feature-equivalent.

## Server Contract Boundary

`contracts/tapal-server.openapi.json` is a promoted, public-safe wire contract.
Contract tests lock its current documented version surface; Server tests cover
operational health endpoints. App has no runtime gateway caller yet.

Planned server-backed use cases use a versioned client behind shared
Domain/Application contracts and an Infrastructure adapter. The public App
build must remain independent of private Server projects, source, and repository
layout. Promoted wire contracts define that boundary; they do not establish that
an authenticated feature caller or production gateway is implemented.

AI execution belongs on the separate private .NET API gateway Server or through
supported OS-provided local-model APIs. App does not bundle model weights or own
an inference runtime. The client remains permanently free, and normal mail,
offline work, and direct provider access do not require optional gateway AI.
Consent, supported OS capabilities, real gateway callers, authentication, and
production hosting remain implementation and validation work.
