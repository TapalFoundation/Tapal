# Files Native Accessibility And Packaged Workflow

Date: 2026-08-03

## Scope

This evidence covers the CP-018 Files workspace in the exact self-contained
macOS `osx-arm64` package. It verifies native accessibility actions, local
attachment search and preview, guarded default-app open, safe attachment reuse
in a draft without sending, and exact source-message return.

The run used an isolated `TAPAL_HOME` with Tapal's synthetic smoke mailbox. No
personal mailbox, provider account, credential, or external service was used or
changed. This does not certify live-provider download behavior, antivirus,
hostile receiving applications, physical storage failures, or VoiceOver
comprehension.

## Defect Found And Fixed

The Files panel rendered correctly but its inner controls did not enter the
native macOS accessibility tree. A second defect left the native action labelled
as **Confirm opening first indexed attachment** after the guarded open had
completed and the visible button had returned to **Open**.

- Extended the maintained Avalonia Native patch with a state-aware Files search
  field and native actions for refresh, clear, scope, paging, preview, save,
  guarded open, recovery, draft reuse, and source return.
- Added managed bridge state for result availability and per-action capability.
- Routed native actions through the same view-model commands as the visual UI.
- Refreshed native state when the Files operation summary changes, keeping the
  confirmation action synchronized after a successful external open.
- Added UI contract coverage for the native routes, state export, confirmation
  transition, draft reuse, source return, and absence of a queued send.

## Automated Verification

| Gate | Result |
| --- | --- |
| Focused Files workspace/native-action UI tests | 2 passed |
| macOS packaging/native-patch unit tests | 10 passed before the managed-only refresh fix; patch unchanged afterward |
| Fresh pinned Avalonia 11.3.16 native build | Passed |
| Self-contained `osx-arm64` package with local DMG skip | Passed |
| Shipping assembly policy | Passed |
| Strict deep local signature | Valid on disk and satisfies its designated requirement |
| Native Files accessibility export | Present |
| Packaged Files-to-Mail route/resource/AX smoke | Passed |

The packaged smoke exposed one `1440x900` layer-zero Tapal window and one native
`AXWindow`. After forced full collection it used 331,200,136 of 536,870,912
allowed managed bytes and 497,565,696 of 943,718,400 allowed working-set bytes.

`TAPAL_PACKAGE_SKIP_DMG=1` used the packager's supported local app-bundle smoke
path. DMG creation was intentionally not part of this checkpoint; an earlier
attempt on this host reached a valid signed app and then failed because
`hdiutil` reported `Device not configured`.

## Human-Style Packaged macOS Verification

Computer Use operated the exact package and verified:

1. Opened Files through its native labelled action.
2. Set the native **Search files** field to `receipt` and received one result.
3. Selected **Preview first indexed attachment** and read the synthetic local
   text preview without saving or changing provider mail.
4. Selected **Open first indexed attachment** and observed the native action
   change to **Confirm opening first indexed attachment**.
5. Confirmed the guarded open and observed the native action return to **Open**
   immediately after the local copy was handed to the default application.
6. Selected **Add first indexed attachment to draft**. The composer opened with
   one 25-byte attachment, an empty recipient field, disabled Send, and
   **No queued send to undo**.
7. Selected **Open first indexed attachment source message** and returned to the
   exact synthetic `Travel receipt` message while preserving the unsent draft.

Visual evidence:

- `images/native-mobile-2026-08-02/38-macos-files-search-preview.jpg`
- `images/native-mobile-2026-08-02/39-macos-files-add-to-draft.jpg`
- `images/native-mobile-2026-08-02/40-macos-files-source-message.jpg`

## Artifact Identity

- Managed UI assembly SHA-256:
  `327bff60671f571465f3004f5952f241ecb3a04c64d5b259e5abb2e0c2cef3c4`
- Patched Avalonia Native SHA-256:
  `c494c089c7f1f93c4d710cc1a9dd8fe266cd51de4fb328ca7d9a9a0c9700ef67`

## Remaining Boundary

CP-018 remains `Partial`. Local Files behavior and the packaged Computer Use
workflow are now implemented and evidenced. Remaining work is live-provider
download progress/cancellation/partial failure and explicit server-impact
review, antivirus plus exact quarantine/hostile-file evidence, physical
disk-full/read-only behavior, and complete packaged keyboard focus and
VoiceOver narration.
