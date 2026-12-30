# Theme Token And Contrast Report

Updated: 2026-07-17

Public projection: `docs/release/public-readiness-status.md`. The sole
current task/completion authority is the private organization
`Requirements/Execution/tapal-ongoing-goal-checklist.md`; exact dated
evidence remains in the private workspace.

## Current Direction

- Light uses an off-white application canvas with independent white foreground
  cards. Neutral text, disabled states, spacing, and subtle shadows carry the
  hierarchy without section divider lines. Tapal rust/coral/blush are reserved
  for brand identity, focus, selection, and primary actions.
- Dark uses the canonical near-black/charcoal family. Logo colors are not used
  as canvas or panel washes.
- Success, warning, danger, information, privacy, provider-limited, offline,
  protected, local-intelligence, and cloud-boundary roles have separate token
  identities.
- High Contrast uses white/cool-white surfaces, near-black text, strong borders,
  and a restrained branded focus color.

## Core Tokens

| Role | Light | Dark | High Contrast |
| --- | --- | --- | --- |
| Canvas | `#F2F4F7` | `#0B0D10` | `#F4F7FB` |
| Surface | `#FFFFFF` | `#111419` | `#FFFFFF` |
| Raised | `#FFFFFF` | `#171B21` | `#FFFFFF` |
| Subtle/elevated | `#F7F8FA` | `#1E232A` | `#F4F7FB` |
| Primary text | `#1A1D21` | `#F5F7FA` | `#050505` |
| Secondary text | `#505862` | `#BBC2CC` | `#20242A` |
| Muted text | `#68727E` | `#858E9A` | `#20242A` |
| Quiet border | `#E5E8EC` | `#2C333C` | `#111827` |
| Strong border | `#C8CDD4` | `#3A424D` | `#111827` |
| Focus | `#E35336` | `#FF806A` | `#9E3A26` |

## Semantic Tokens

| Meaning | Light | Dark |
| --- | --- | --- |
| Success/protected | `#1E6B45` | `#6CE9A6` |
| Warning/provider-limited | `#8A4B08` | `#FDB022` |
| Error/destructive | `#B42318` | `#F97066` |
| Information | `#175CD3` | `#84ADFF` |
| Privacy | `#5B4DB7` | Uses high-contrast text/icon treatment pending component mapping |
| Offline | `#505862` | Uses neutral secondary/muted treatment pending component mapping |
| Local intelligence | `#2563A6` | Uses information/local-label treatment pending component mapping |
| Cloud boundary | `#68727E` | Uses neutral muted treatment pending component mapping |

Every state still requires text/icon/shape/programmatic state at component level;
the token alone is not accessibility evidence.

## Automated Contract

Run `bash scripts/check-theme-contract.sh`.

The gate:

- Parses the AXAML and rejects duplicate or missing design resources.
- Locks the canonical Light, neutral Dark, and High Contrast core values.
- Rejects obsolete brown Dark tokens.
- Requires the semantic role registry.
- Computes 20 foreground/background contrast pairs.
- Rejects raw colors in `MainWindow.axaml`.
- Allows raw colors outside the resource registry only inside `BoxShadow`
  values, where Avalonia requires the full shadow literal, and restricts those
  shadows to an approved neutral-alpha palette.
- Rejects missing token references and decorative gradients in the main view.
- Requires every major shell/workspace region to opt into the shared
  `TopLevelCard` contract with a semantic owner class.
- Rejects the retired pane-seam and rail-separator resources.

## Top-Level Card Contract

The shared `TopLevelCard` style defines the normal Light surface as white with
an 8 px radius, no section border, clipped content, and restrained elevation.
Dark uses neutral `#171B21` raised cards over the `#0B0D10` canvas. High
Contrast deliberately replaces the decorative shadow with a 2 px functional
outline.

Twenty-one named owners cover:

- Welcome story and setup.
- Global Command Bar and Status Bar.
- Home story, outcome, and safety regions.
- Account Rail, Conversation List, Content Workspace, Context Rail, and
  companion workspace.
- Cleaning Assistant navigation, queue, and review.
- Provider navigation/workspace.
- Activity navigation/workspace.
- Settings navigation and the active settings-section card, including Writing.

The 2026-07-17 package had a historical 30-capture card-core gallery at
`1180x760`: ten Light, ten neutral Dark, and ten High Contrast states. It
covered Welcome, account setup, no-account Home, Settings, Writing, seeded Mail,
three collapsed layouts, and Cleaning Assistant. The cited
`artifacts/verification/card-surface-2026-07-17/` directory is absent from
the current working tree after artifact cleanup; a new exact-package gallery
and human accessibility review remain open release evidence.

## Remaining Certification

This report records the token and card-hierarchy source contract, while exact
current-package rendering remains unverified. The broader Train 1 gate still
requires the complete
all-window/all-workspace loading, error, offline, partial, recovery, density,
Reduced Motion, color-not-only, keyboard, focus, and VoiceOver matrix.
