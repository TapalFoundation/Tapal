# Tapal Communication Shell Implementation Status

**Date:** 2026-07-17
**Status:** Implemented and locally verified in the exact macOS alpha app bundle
**Package:** private macOS alpha evidence artifact

This is a dated record for that alpha package. It does not certify the current
migrated source or desktop/iOS/Android packages; exact-package, native
accessibility and human UI validation remain final-phase gates.

## Shell Contract

Tapal's persistent desktop shell now uses these canonical region names:

| Region | Purpose | Current behavior |
| --- | --- | --- |
| Global Command Bar | Communication mode, global search, context-sensitive primary action, refresh, and region controls | Always spans the full application width while the communication shell is visible |
| Account Rail | Connected email accounts and unified account scope | Collapsible, restorable, and horizontally resizable |
| Conversation List | Mailbox filters, daily brief, and message list | Collapsible, restorable, and horizontally resizable |
| Content Workspace | Selected-message reader and message-specific actions | Collapsible and restorable without hiding the Account Rail or Conversation List |
| Context Rail | Mail, Cleanup, Calendar, Contacts, Tasks, Assistant, setup, support, and app-wide destinations | Collapsible, restorable, and horizontally resizable |
| Status Bar | Active mode, latest status, and mailbox scope summary | Full-width, collapsible, and restorable |

The Global Command Bar is the only region that owns collapse/expand controls. A collapsed region leaves no internal handle, arrow, rail, or decorative remnant. The corresponding restore control remains in the Global Command Bar.

## Card Surface Contract

- Every major shell and route region opts into the shared `TopLevelCard` style
  and carries a semantic owner class.
- Light places white cards on the off-white `#F2F4F7` canvas.
- Normal Light and Dark cards use spacing and restrained elevation instead of
  section outlines or divider lines.
- Dark places neutral charcoal raised cards on a near-black canvas.
- High Contrast keeps the same geometry but replaces shadows with strong
  functional outlines.
- The 8 px gaps between visible cards also own pane resizing. Retired seam and
  rail-separator resources are no longer present.
- Settings navigation and the active settings page, including Writing, are
  independent cards. Cleaning Assistant, Providers, Activity, Home, and
  onboarding use the same top-level ownership model.

## Communication Modes

- Mail is the active and currently available mode.
- Chat, Calls, Meetings, and Files are visible as disabled future modes.
- The mode switcher is on the left of the Global Command Bar.
- Mail search is centered.
- The dynamic primary action is `Connect` without an account and `New` when mail is available.
- Region controls are grouped on the right.
- Mode and region controls use icon-backed buttons with accessibility names and help text.

## Resize Behavior

- Account Rail: default 236 px, minimum 188 px, maximum 340 px.
- Conversation List: default 392 px, minimum 300 px, maximum 560 px.
- Context Rail: default 172 px, minimum 164 px, maximum 300 px.
- Drag handles sit only in the gaps between visible regions.
- Handles support pointer dragging and Left/Right Arrow resizing.
- Each region remembers its last valid width through collapse and restore.

## Accessibility Behavior

- Native macOS accessibility exposes state-aware top-bar actions for all five collapsible regions.
- Collapse actions become matching expand actions after state changes.
- Region, search, mailbox-filter, message-action, compose, Settings, and Context Rail actions remain available in the native tree.
- Native Settings navigation names now match the visible XAML action names, including `Open Viewing settings`, `Open Writing settings`, and `Open About Tapal settings`.
- Commands and Shortcuts state smoke closes keyboard-first overlays with Escape, matching their intended workflow.

## Verification Evidence

Passing evidence for the exact package includes:

- Release `osx-arm64` self-contained build with 0 warnings and 0 errors.
- Strict deep code-signature verification for the ad-hoc local alpha bundle.
- Exact SHA-256 identity between the rebuilt patched Avalonia native library and the library inside the app bundle.
- The latest source passes 129 unit tests, 207 integration tests, 2 contract
  tests, and 267 UI tests. The last exact package predates the Files, private
  task-reminder, and scalable task-index tranches and retains its
  112/188/2/260 package evidence until the native bridge is rebuilt.
- Focused shell/UI regressions for structure, collapse state, width persistence, native actions, and packaging.
- Unseeded and synthetic-mailbox packaged launch smoke with one native `AXWindow` and enforced memory budgets.
- Full 39-state Light visual/action smoke.
- Dark and High Contrast shell state matrices.
- Minimum 1180x760, laptop 1366x768, and desktop 1440x900 visual captures.
- Computer Use verification of all five state-aware collapse/restore controls on the exact synthetic-mailbox package.
- Current Computer Use verification of Mail, Settings, Writing, and a
  zero-remnant Account Rail collapse on the exact package.
- Two exact-package ten-cycle Mail, Calendar, Contacts, Tasks, and Assistant
  churn runs below the unchanged seeded resource limits after the inactive
  Tasks editor was moved behind a releasable deferred boundary.
- Source-level Files routing is now included in the churn and full-state smoke
  scripts; exact-package Files resource numbers remain pending the native
  accessibility rebuild.
- Source-level Tasks now uses bounded 40-row UI pages over an encrypted FTS
  index and has passed a 100,000-task paging/search/memory fixture; exact-package
  scale/resource and human accessibility numbers remain pending.
- Source-level Files has passed a 100,000-attachment two-account paging/FTS/
  scope/latency/memory fixture, and all missing-content recovery routes retry
  only the source account; exact-package provider and human evidence remains
  pending.
- A 30-capture minimum-window card-surface gallery spanning Light, neutral
  Dark, and High Contrast.

Evidence images and exact package identities are retained in the private
workspace release-evidence archive; personal or mail-derived captures are not
published in the App repository.

## Human QA Findings And Corrections

Human-style visual inspection found and corrected two issues that source assertions alone did not catch:

1. Content Workspace collapse initially hid the entire mail workspace. Its ownership now applies only to the reader card, so Account Rail and Conversation List remain visible.
2. Native Settings navigation used short labels while the state harness and visible buttons used action names. Native labels now match the visible accessibility contract.

Computer Use could activate and verify all top-bar region controls. Its coordinate drag API could not target the Avalonia window's transparent resize gaps on this host (`windowNotFoundAtPosition`), so pointer resizing remains covered by the implemented pointer handlers, width-clamp/state tests, keyboard resize path, and visual layout verification rather than a successful Computer Use drag trace.

## Release Boundary

This shell tranche is implemented; it does not make the whole Tapal product production-ready. The package is an ad-hoc signed local alpha. Trusted signing, notarization/store review, clean-device testing, live-provider certification, full assistive-technology certification, mobile native-service parity, and the remaining gates stay open in the sole private
`Requirements/Execution/tapal-ongoing-goal-checklist.md`. The public
`docs/release/public-readiness-status.md` is a dated projection.
