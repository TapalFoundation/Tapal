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

- Domain has no project references.
- Application references only Domain.
- Infrastructure never references UI or executable hosts.
- UI never references executable hosts.
- Desktop, Android, and iOS hosts reference shared layers and contain no
  business rules.
- The iOS host targets both iPhone and iPad through `UIDeviceFamily`.
- `App.axaml.cs` attaches the same shared root through desktop and single-view
  Avalonia lifetimes.
- CI enables SDK analyzers, treats new warnings as errors, verifies `dotnet
  format`, and exempts only documented mobile trimming/page-alignment debt and
  an unavailable vulnerability-feed warning.

## Transitional Debt

The extracted UI still owns concrete workflow services and references several
implementation projects directly. This predates the repository split. New
features must enter through Domain/Application contracts; existing direct UI
edges will move into Infrastructure or dedicated adapters incrementally. A
stable release requires this list to be eliminated or explicitly accepted by a
public architecture decision.

Platform hosts currently share the desktop service composition. Native Android
and Apple secure storage, OAuth browser callback handling, notifications,
lifecycle behavior, file handoff, and accessibility services remain required
before those hosts can be called feature-equivalent.

## Server Contract Boundary

`contracts/tapal-server.openapi.json` is a promoted, public-safe wire contract,
not a private Server source reference. Contract tests lock its current
documented version surface; Server tests cover operational health endpoints. A generated runtime client will be added only
when App has a real server-backed use case; the checked contract prevents that
future client from coupling to the Server repository layout.
