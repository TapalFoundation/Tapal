# 0014 - Shared Cross-Platform App With Thin Hosts

**Status:** Accepted

## Context

Tapal's first Avalonia composition made the shared root a desktop `Window`.
Android and iOS projects could compile around that assembly, but single-view
mobile lifetimes had no root control and therefore did not provide a usable
application. The product requirement is capability parity across macOS,
Windows, Android, iPhone, and iPadOS, with adaptive presentation.

## Decision

- `Tapal.UI` owns one shared `UserControl` root.
- `Tapal.Platform.Desktop` uses the classic desktop lifetime and wraps the root
  in a resizable native window.
- `Tapal.Platform.Android` and `Tapal.Platform.iOS` use Avalonia's single-view
  lifetime and attach the same root directly.
- The iOS host declares both phone and tablet device families, so it is also the
  iPadOS host.
- Hosts configure Bootstrap and platform-native adapters; they contain no mail,
  cleanup, provider, sync, or policy rules.
- Shared capabilities remain constant. Layout, density, navigation, safe areas,
  pointer/touch/keyboard behavior, and native integrations adapt to platform and
  available space.

## Consequences

Desktop-only window behavior such as title-bar drag, icon, and smoke-size
override belongs to the desktop wrapper. File picking resolves from the active
`TopLevel`, so the shared view works with either lifetime. Architecture tests
enforce both lifetime paths and host reference boundaries.

Compilation is not platform certification. Native mobile secure storage,
notifications, OAuth handoff, lifecycle, accessibility, AOT/trim correctness,
real-device adaptive UX, signing, and store delivery remain explicit release
gates in `docs/release/public-readiness-status.md`.
