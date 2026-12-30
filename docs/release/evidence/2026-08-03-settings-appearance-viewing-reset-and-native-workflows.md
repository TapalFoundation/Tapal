# Settings Appearance And Viewing Reset Workflows

Date: 2026-08-03

## Scope

This evidence covers a CP-021 Settings durability and recovery slice in the
exact self-contained macOS `osx-arm64` package. It adds page-level Reset
Appearance and Reset Viewing actions with persisted typed defaults, audit
entries, keyboard order, native macOS accessibility actions, visible Status Bar
feedback, and restart proof.

The run used an isolated `TAPAL_HOME` and Tapal's synthetic sample mailbox. No
personal account, credential, provider, message, or external service was used
or changed.

## Behavior Implemented

- `AppearancePreferenceService.ResetAsync` persists the canonical appearance
  defaults through the same owner-only atomic writer as ordinary changes.
- Reset Appearance restores Light theme, Comfortable density, system-derived
  motion behavior, and standard contrast. It does not change mail.
- `MailViewingPreferenceService.ResetAsync` persists canonical message-list,
  grouping, read-state, reader-header, smart-address, unread-emphasis, and
  reader-summary defaults.
- Reset Viewing restores Comfortable density while preserving the current
  theme, motion, and contrast choices. This is intentional because density is
  presented as a Viewing concern but stored with reusable shell appearance
  preferences.
- Both operations publish explicit success/failure Status Bar text and
  content-free user/Tapal audit entries.
- Both visual controls have stable tab order, accessible names, and help text.
- The maintained Avalonia Native patch exposes
  `settings-general-reset-appearance` and `settings-viewing-reset` through the
  same view-model commands as the visible buttons.

## Defect Found And Fixed During Human Testing

The first packaged human pass found that Reset Viewing restored preview,
grouping, read-state, reader, address, unread, and summary defaults but left the
interface at High Density. The button's help text promised default density, and
the overview visibly reported **High Density density** after the reset.

The reset now coordinates the two typed preference services: it restores only
Comfortable density in appearance preferences while preserving theme, motion,
and contrast, then applies the remaining Viewing defaults. The focused
regression now deliberately starts at High Density before invoking Reset
Viewing.

## Automated Verification

| Gate | Result |
| --- | --- |
| General/Viewing reset and native-action UI tests | 2 passed |
| Broader Appearance/Viewing UI tests | 10 passed |
| macOS packaging/native-patch unit tests | 10 passed |
| Full unit suite | 170 passed |
| Full UI suite | 317 passed, 0 failed, 0 skipped in 21m33s |
| Release UI compilation | Passed with 0 errors; the unavailable NuGet vulnerability metadata feed emitted `NU1900` environment warnings |
| Fresh pinned Avalonia Native 11.3.16 build | Passed for universal arm64/x86_64 output |
| Self-contained `osx-arm64` package with local DMG skip | Passed |
| Shipping assembly policy | Passed |
| Strict deep local signature | Valid on disk and satisfies its designated requirement |

Dependency/security scanning remains deliberately deferred to the end-of-goal
security gate, as required by the current execution instruction.

## Human-Style Packaged macOS Verification

Computer Use operated the exact package and verified:

1. Opened synthetic Sample Mail, the right-rail Settings workspace, and General.
2. Confirmed Reset Appearance was a separately labelled native action with
   explanatory help.
3. Changed to Dark, Reduced Motion, and High Contrast, then reset the page.
4. Observed Light, Comfortable, Standard Motion, Standard Contrast, plus
   **Appearance settings reset** in both the page and Status Bar.
5. Opened Viewing and confirmed Reset Viewing was a separately labelled native
   action.
6. Changed density, preview lines, conversation grouping, reader header, raw
   address display, unread emphasis, and reader summary.
7. Invoked the first Reset Viewing implementation and found the High Density
   persistence defect described above.
8. Rebuilt the package, invoked Reset Viewing again, and observed Comfortable
   density plus all canonical Viewing defaults and **Viewing settings reset**.
9. Restarted the exact package with the same isolated profile and confirmed the
   Comfortable/one-line/individual/keep-unread/standard-header/smart-name/bold-
   unread/summary defaults remained persisted.

Visual evidence:

- `images/native-mobile-2026-08-02/43-macos-settings-appearance-reset.jpg`
- `images/native-mobile-2026-08-02/44-macos-settings-viewing-reset.jpg`

## Package Evidence

- Packaged startup/resource smoke before the final managed-only density fix:
  one `1440x900` window, one native `AXWindow`, 102,453,880 managed bytes of a
  200 MiB ceiling, and 415,776,768 working-set bytes of a 600 MiB ceiling.
- Final executable SHA-256:
  `51290235d4d463cf15e8a4445fcc1788f5f011926abe79190f803bf1e3231518`
- Final managed UI assembly SHA-256:
  `70430f12672b1bea16452a2dfdcb7a5ed42128161c067696a315653e2222e448`
- Final patched Avalonia Native SHA-256:
  `83c983589001f4906fe424615b275eccd2cd82ecfd97a62aa4007b4a871226eb`

The first full package command reached a valid signed app and then hit the
known host-level `hdiutil: Device not configured` limitation. The supported
`TAPAL_PACKAGE_SKIP_DMG=1` path subsequently completed successfully. This slice
does not claim a new DMG or distribution result.

## Remaining Boundary

CP-021 remains `Partial`. Appearance, Viewing, Mail reminder defaults, and
Notifications now have tested reset foundations, but every remaining Settings
goal still needs one canonical default/scope/apply-or-immediate/cancel/reset/
restart/audit/redaction contract. Package smoke is also still required for all
goal pages and error states, followed by complete keyboard/VoiceOver
certification and the independent final security review at the end of the
overall implementation goal.
