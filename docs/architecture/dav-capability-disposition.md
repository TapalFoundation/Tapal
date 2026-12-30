# CalDAV & CardDAV Explicit Capability Disposition (`L1667`)

## Status in This Build

CalDAV and CardDAV are **explicitly `Unavailable`** in this build (`TapalDavCapabilityRoutePolicy` / `ITapalDavCapabilityPolicy`), and no implicit background sync, UI action, or credential admission path is activated through `Tapal.Providers.Dav`.

## Architecture Boundaries

- **Account, Principal & Incarnation Ownership:** Any future DAV activation must carry an explicit `account_id`, non-empty `account_incarnation_id`, and verified principal identifier; legacy or unincarnated accounts remain refused.
- **Explicit Disabled / Unsupported State:** `MainWindowViewModel.DavCapabilityStatus` reports `TapalDavCapabilityState.Unavailable` with a clear explanation until live-provider testing completes.
- **No Unwired Fallback Writes:** Calling `TapalDavCapabilityRoutePolicy.EvaluateAction(...)` fails closed with `dav_capability_unavailable` before any network request or local writeback runs.
- **Retained Future Validation (`L1668`):** Live-provider CalDAV/CardDAV protocol transaction tests and credential flows remain tracked separately under `L1668` (Figma `12:274`).
