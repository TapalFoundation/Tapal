# Changelog

All notable changes to Tapal will be documented in this file.

This project follows Semantic Versioning while pre-1.0 APIs and workflows may
still change quickly. Dates use `YYYY-MM-DD`.

## Unreleased

These entries record source changes under development. They are not certification
of the current working tree or release packages. See the
[public readiness status](docs/release/public-readiness-status.md) for the
validation and distribution gates that remain open.

### Fixed

- Added CI-enforced Android 16 KB page-size compatibility for Release APK/AAB
  native libraries, upgraded the Android SkiaSharp assets, moved SQLite provider
  ownership into executable platform hosts, and replaced Android's legacy
  SQLCipher bundle with Zetetic's 16 KB-compatible SQLCipher artifact.
- Aligned MCP send and draft queue payloads with provider replay contracts.
- Made first-run Gmail and Outlook setup select the working IMAP setup profiles
  while still explaining native OAuth as the preferred future path. This
  intermediate choice was later superseded by native OAuth-first setup; manual
  IMAP remains a fallback.
- Added custom IMAP/SMTP first-run setup fields for unknown domains.
- Kept credential username auto-fill synced with the email address until manual
  username edit.
- Disabled composer send and draft commands when no real account identity is
  configured, with an inline setup message.
- Persisted MCP agent audit events in the local SQLite store and reload them in
  the Audit panel on startup.
- Enforced the provider-neutral queued-operation payload contract across UI,
  MCP, and IMAP replay, including provider message ID persistence for imported
  mail.
- Added Gmail and Microsoft Graph replay adapters for provider-neutral queued
  send, draft, read, flag, move/archive, and delete payloads.
- Added provider-aware background sync dispatch for native Gmail and Microsoft
  Graph account profiles, including post-sync queued-operation replay.
- Added a Contacts provider writeback review and confirmation flow that explains
  local-only, missing-account, ambiguous-account, and ready Gmail/Graph contact
  sync states, offers an account picker when multiple native accounts could own
  a provider-linked card, then routes confirmed contact updates through the
  provider writeback services only after explicit user confirmation. Later
  safety work held Graph contact writes before dispatch and held ambiguous
  multi-account routes; the current admitted write path is narrower.
- Added provider-contact writeback recovery guidance so retryable provider
  failures keep `Confirm Sync` available, while reconnect-required credential or
  permission failures disable retry until account repair.
- Added provider-contact conflict recovery so stale-etag/precondition/duplicate
  provider failures disable blind retry and ask the user to refresh contacts and
  review the correct survivor before confirming again. This guidance applies
  only to admitted writes; Graph contact mutation is currently held.
- Blocked duplicate contact merges when a candidate group contains multiple
  distinct provider resource ids, preserving all local cards until a
  provider-aware survivor decision exists.
- Added a persistent `Keep Separate` resolution for provider-linked duplicate
  contact conflicts so reviewed multi-provider groups can leave the duplicate
  queue without merging local cards or changing provider address books.
- Added contact photo metadata persistence, vCard `PHOTO` import, Gmail People
  photo readback, and photo-aware Contacts avatars that render local/data photos
  while avoiding silent remote provider-photo fetches.
- Added an explicit Contacts `Fetch Photo` action for provider-linked Gmail and
  Microsoft Graph contacts that downloads with the routed native OAuth account,
  caches the image locally, updates only Tapal's local contact photo path, and
  leaves provider contacts and mail unchanged. Graph photo fetch is now held
  before any provider request; the admitted route is Gmail only.
- Added provider-photo cache metadata, 90-day stale-cache pruning, and a
  `Refresh Photo` state for Tapal-owned cached provider photos while protecting
  imported/local contact photos from accidental provider overwrite. The guarded
  prune routine has no production caller yet; automatic cleanup is pending.
- Added Microsoft Graph contact-folder selection for provider-linked contacts,
  including folder discovery, account-level scope persistence, selected-folder
  sync/writeback routing, and checkpoint protection against stale folder
  cursors. Selected named-folder read/sync has a narrower current route;
  Graph contact writeback remains held.
- Added an explicit duplicate-contact survivor picker for safe local and
  one-provider merges, preserving the selected local card while retaining merged
  metadata and keeping multi-provider conflict merges blocked.
- Staged explicit provider writeback review after safe one-provider duplicate
  survivor merges, so preserved provider-linked contacts can be confirmed to
  Gmail or Microsoft Graph only after the user presses `Confirm Sync`. The
  current Graph branch holds before provider mutation.
- Hardened the packaged macOS visual smoke harness for scaled multi-display
  setups by sizing profiles against the main launch display and accepting
  larger OS-clamped windows while still rejecting windows below the usable
  target size.
- Added stateful account, message-list, and app-menu rail collapse labels,
  tooltips, accessibility help text, and status updates so pane controls explain
  whether they will collapse, expand, or restore the message list from a
  companion panel.
- Added Cleaning Assistant eligible/protected scope counts and execution
  filtering so mixed cleanup groups can act on safe messages while visibly
  skipping protected finance/security-style mail.
- Added deterministic Cleaning Assistant campaign grouping for repeated weekly
  digests, daily briefings, daily deals, product updates, receipts/shipments,
  and security alert patterns, including natural weekly newsletter/report/
  statement wording and higher ranking than generic category buckets.
- Hid account repair, reconnect, export, and import controls from Settings >
  Accounts until a real mailbox exists, replacing them with a calm no-account
  setup state.
- Renamed user-facing Settings sections and support controls so the main
  Settings surface says Mail, Writing, Safety, Helpers, Support, and About
  Tapal instead of technical agents/diagnostics wording.
- Made Settings > Support task-oriented with a plain-language guide,
  Connection Health, Pending Mail Work, Redacted Support Bundle, Import Mail,
  and friendlier pending-work/safe-export copy instead of diagnostics and
  provider-replay jargon.
- Extended the packaged macOS state visual smoke to capture Settings >
  Support directly.
- Made Settings > Helpers task-oriented with trusted helper-app access,
  one-time access-pass guidance, preview-first app configuration, revocation,
  friendlier right-rail state, and native accessibility labels instead of
  MCP/agent/client terminology.
- Extended the packaged macOS state visual smoke to capture Settings >
  Helpers directly.
- Reworked Settings > Support > Import Mail into a grouped source-first flow
  with one local source path, Message files, Contacts file, and Mail app
  libraries choices instead of a stacked column of import buttons.
- Extended the packaged macOS state visual smoke to scroll Support and capture
  the Import Mail controls directly.
- Made Settings > Privacy task-oriented with a plain-language guide, Mail
  Content, Local Intelligence, Cloud Boundary, and Support And Helpers sections
  that explain what can load, what stays local, and what stays out of support
  exports, and replaced the unreadable disabled Cloud AI checkbox with a
  readable status row in Settings and first-run Privacy after packaged
  screenshot review.
- Extended the packaged macOS state visual smoke to capture Settings >
  Privacy directly.
- Made Settings > About Tapal task-oriented with a status guide, release
  snapshot, safe-trial boundary, and production-blocker summary before the
  detailed readiness checklist.
- Extended the packaged macOS state visual smoke to capture Settings > About
  Tapal directly.
- Made Settings > Cleanup task-oriented with a cleanup guide, scan state,
  learned choices, replay/recovery state, and calmer action labels before the
  existing redacted batch history.
- Extended the packaged macOS state visual smoke to capture Settings > Cleanup
  directly.
- Made Settings > Viewing task-oriented with a reading guide, Message List,
  Read State, Reader Pane, and Names And Signals groups plus dynamic summaries
  for density, previews, grouping, read timing, header detail, smart addresses,
  unread emphasis, and summary previews.
- Extended the packaged macOS state visual smoke to capture Settings > Viewing
  and a scrolled Settings > Viewing lower-controls state directly.
- Made Settings > Mail task-oriented with a daily defaults guide, Reminder
  Defaults, Open Reminders, and Labels And Categories groups plus dynamic
  summaries for Snooze/Follow Up timing, selected reminders, labels/categories,
  and local safety boundaries.
- Extended the packaged macOS state visual smoke to capture Settings > Mail
  and Settings > Mail labels/categories directly.
- Made Settings > Writing task-oriented with a composing guide, Sender
  Identity, Reply Templates, and Vacation Reply groups plus dynamic summaries
  for aliases/signatures, reusable replies, draft-only vacation replies, and
  draft safety.
- Fixed the Settings > Writing reusable-template picker so it renders template
  names/details instead of the underlying view-model type name.
- Extended the packaged macOS state visual smoke to capture Settings > Writing
  and a scrolled Settings > Writing vacation-reply state directly.
- Made Settings > Rules preview-first with a Rules guide, Build Rule,
  Test First, Saved Rules, and Preview Results groups plus dynamic summaries
  for saved rules, current draft, preview results, and apply safety.
- Exposed `Stop after first matching rule` in Settings > Rules and replaced
  raw rule enum labels with user-facing picker labels such as `Mark as read`,
  `Move to folder`, and `Apply label/category`.
- Serialized queued native mail actions so fast accessibility or keyboard
  triggers cannot overlap rule Preview, Dry Run, Apply, export, or import work.
- Extended the packaged macOS state visual smoke to capture Settings > Rules
  and a Settings > Rules preview state directly.
- Made Settings > Safety task-oriented with a Safety guide, Sender Trust,
  Saved Senders, and Blocked Cleanup sections plus dynamic summaries that
  separate future sender trust from current-mail cleanup confirmation.
- Added a visible saved safe/blocked sender review list in Settings > Safety so
  sender preferences can be selected, edited, or removed without relying on a
  hidden selection target.
- Extended the packaged macOS state visual smoke to capture Settings > Safety
  directly.
- Added the first modern-client visual refresh pass by replacing the generic
  blue accent spine with Tapal logo-derived forest, cream, coral, blush, rust,
  and umber design tokens across the core theme.
- Updated the startup fallback paint-check surface and contact/avatar palette
  to use the new Tapal brand direction.
- Updated UI regression coverage to pin the Tapal brand token set, prevent old
  generic blue accent regression, and keep the right-rail rules preview binding
  current.
- Softened the mailbox shell by flattening resting toolbar/filter/right-rail
  buttons, calming light and dark shell borders, removing platform-blue selected
  list chrome from the account rail and message list, and thinning dark selected
  message accents.
- Reduced message-list metadata density by rendering row signal chips as
  lighter markers, and added reader action hierarchy for primary reply actions,
  utility actions, and risk-tinted delete/junk actions while preserving existing
  commands and keyboard help.
- Promoted the Cleaning Assistant workspace toward a primary cleanup cockpit by
  renaming the main surface to `Cleanup Cockpit`, replacing raw scan status in
  the companion rail with a user-facing review-queue summary, adding a
  `Scan / Review / Approve / Recover` workflow strip, and styling the strip for
  light, dark, and high-contrast themes.
- Tightened Cleaning Assistant selected-group approval by replacing the generic
  decision preview stack with an `Approve This Group` section and highlighted
  `Selected Action` card that keeps the action picker, impact, provider
  coverage, and `Apply Decision` command together.
- Added a visible Cleaning Assistant `Subscription Cleanup` lane that shows
  whether the selected group is `One-click ready`, `Draft ready`, a manual web
  unsubscribe link, or has no standards-based unsubscribe header.
- Shortened the Cleaning Assistant approval checklist scope status so the
  narrow inspector stays readable while protected-message skip details remain
  visible in the row body.
- Hardened the packaged macOS state visual smoke first-run path so it can
  continue from either the welcome `Get Started` action or an already-visible
  account setup state.
- Added deterministic Cleaning Assistant evidence summaries that explain why
  each cleanup group exists using local signals, protected-message skips,
  unsubscribe availability, and eligible recommendation counts.
- Added selected-provider certification gates in the Providers workspace for
  auth, sync, send/drafts, folders/labels, search, attachments, replay, and
  recovery, with POP/legacy kept blocked from normal setup.
- Added a packaged macOS state visual smoke that captures welcome, account
  setup, no-account home, Cleaning Assistant, Settings, seeded mailbox,
  composer, and seeded Cleaning Assistant states, then fixed the dark composer
  surface and footer so send/draft/schedule/undo controls remain visible.
- Simplified the no-account Home clear path so `Connect Mail` is the single
  dominant setup action, `Privacy Choices` is the lone secondary trust/settings
  action, the duplicate guided-setup footer button is gone, and the Cleaning
  Assistant promise stays visible as a passive `Preview after connect` state.
  Later Home work added `See Tapal work` as another secondary action.
- Calmed the first account setup default before email entry, removed stale
  hidden Home accessibility actions, and rebuilt the packaged macOS native
  overlay with right-rail Cleaning Assistant ownership plus native account/message
  pane collapse actions.
- Extended the packaged state visual smoke to click and capture account-rail,
  message-list, and app-menu collapse/restore states with accessibility handle
  verification.
- Kept the first-run `Get Started` action visible at the minimum supported
  packaged-app window size by separating the welcome story scroll area from
  the fixed primary action row.
- Replaced the first-run welcome capability card strip with readable
  wrap-friendly summary pills and a stronger primary action dock that explains
  one mailbox is enough to begin. The intermediate pills were later replaced
  by a first-minute map and rotating story; the action dock remains.
- Simplified mailbox row signal chips so message lists show values like
  `Executive Mail`, `Inbox`, `Board`, and `Unread` without visible technical
  `Account`/`Folder`/`State` prefixes.
- Calmed the right app rail header into `WORKSPACES` / `App Menu` navigation
  with shorter summary copy, flatter header styling, compact current-state
  pills, and packaged smoke coverage for app-menu collapse/restore. The current
  header title is `Start with mail` before connection or `Switch workspaces`
  afterward.
- Simplified the no-account Home first-minute panel into a Connect / Review /
  Approve path and removed visible shell-map teaching labels before the first
  mailbox is connected.
- Reworked first-run Getting Started story labels from engineering-coded
  language toward user outcomes such as one inbox view, private by default,
  clean the backlog, trusted help, and real mail services.
- Added native Gmail and Microsoft Graph bearer-token account provisioning
  through the account provisioning service, with native API metadata in account
  profiles.
- Moved the companion inspector into a reserved mailbox layout column so
  Calendar, Contacts, AI, MCP, Audit, and Settings panels no longer overlay
  central empty states.
- Clarified the MCP panel tool-surface summary so it distinguishes the 27-tool
  legacy compatibility surface from newer contact and AI extensions.
- Cleared the legacy `apple-mail-mcp` npm audit by refreshing patched
  transitive dependencies and aligning its Node development floor.
- Completed the .NET package vulnerability audit with no vulnerable packages
  reported across the solution at the 2026-08-02 checkpoint. A final audit of
  the current release tree remains pending.

### Documentation

- Added a Shell Navigation, Right Rail, and Collapse contract to the Apple
  Mail/Tapal revamp plan, defining region ownership, toolbar/action placement,
  app-wide right-rail modules, collapse and motion behavior, icon/label rules,
  density/responsive rules, and proof gates for the corrected mail shell.
- Added a Cleaning Assistant execution, automation, and recovery contract to
  the Apple Mail/Tapal revamp plan, defining the scan-to-recovery lifecycle,
  unsubscribe decision semantics, bulk-action safety levels, rule promotion,
  operation history, scale requirements, and proof gates for 100k+ mailboxes.
- Added an Account Setup, Multi-Account, and Provider Trust contract to the
  Apple Mail/Tapal revamp plan, defining email-first setup, provider
  certification language, left-rail account scope, middle-column mailbox
  ownership, account health/recovery states, account mutation rules, and proof
  gates for non-technical setup.
- Added a Search, Command, and Saved Views contract to the Apple Mail/Tapal
  revamp plan, defining search entry points, query vocabulary, result grouping,
  command parity, saved smart views, natural-language/AI search rules,
  provider capability boundaries, and proof gates for keyboard-first retrieval.
- Added a Reader, Composer, and Follow-Up contract to the Apple Mail/Tapal
  revamp plan, unifying reply actions, safe compose, identities, recipients,
  templates, signatures, attachments, AI draft review, send later, undo send,
  reminders, command parity, provider capability labels, and proof gates.
- Added a Daily Brief and command-surface contract to the Apple Mail/Tapal
  revamp plan, defining connected Home card types, ranking rules, command
  parity, layout ownership, empty states, source-backed semantics, and proof
  gates so Home cannot regress into a generic copilot/admin surface.
- Added an attention taxonomy and cleanup grouping blueprint to the Apple
  Mail/Tapal revamp plan, defining category/label/folder/cleanup-group and
  sender-decision vocabulary, default attention lanes, cleanup group types, action
  semantics, group-card requirements, cross-surface placement, and proof gates
  for high-volume mailbox cleanup.
- Added a first-10-minutes experience blueprint to the Apple Mail/Tapal revamp
  plan, turning the non-technical Getting Started/Home requirement into a
  minute-by-minute first-session contract with emotional goals, visible and
  hidden content, copy rules, density rules, evidence gates, and implementation
  implications.
- Added a provider certification proof matrix to the Apple Mail/Tapal revamp
  plan so Gmail, Microsoft Graph, IMAP, SMTP, POP, iCloud, Yahoo/AOL,
  Fastmail, DAV/PIM, imports, and release claims each have certification
  levels, evidence artifacts, allowed user-facing claims, and a stricter rule
  against blanket "all mail servers" language.
- Added a modern mail-client research blueprint to the Apple Mail/Tapal revamp
  plan, translating Spark, Missive, Canary Mail, eM Client, Superhuman, Spike,
  Mailbird, and UX psychology research into concrete Tapal IA, cleanup, AI,
  privacy, team, PIM, customization, and acceptance-criteria decisions, then
  refined the UXPeak section with Computer Use evidence from the requested
  video and channel catalog.
- Added a competitor interaction-pattern inventory and source-backed feature
  gap register to the Apple Mail/Tapal revamp plan, turning Spark, Missive,
  Canary Mail, eM Client, Superhuman, Spike, and Mailbird patterns into
  explicit Tapal requirements for focus inboxes, account scope, sender/list
  control, command speed, contextual AI, workspace modules, provider breadth,
  privacy/security, and customization.
- Added an end-to-end UX flow and state model to the Apple Mail/Tapal revamp
  plan so first launch, account setup, Daily Brief, reading, writing, Cleaning
  Assistant, search/command, sender/list control, right-rail context, settings,
  privacy/support, and provider failure recovery now have required states,
  exits, anti-regressions, navigation ownership rules, state primitives, and
  UX-ready acceptance gates.
- Added email-overload user-pain evidence and an execution workstream map to
  the Apple Mail/Tapal revamp plan, tying research-backed cleanup/search/AI/IA
  decisions to Tapal projects, implementation surfaces, tests, and packaged
  smoke evidence.
- Added screen-by-screen UX contracts to the Apple Mail/Tapal revamp plan so
  Welcome, account setup, Home, mailbox, reader, composer, Cleaning Assistant,
  search, settings, privacy/support/helpers, PIM modules, and failure states
  each have explicit jobs, visible content, deferred content, actions, and
  evidence gates.
- Added adjacent product signals from Shortwave, HEY, Clean Email, and Proton
  Mail plus a build-order decision matrix so shell ownership, true pane
  collapse, first-run, daily brief, Cleaning Assistant, search/command parity,
  AI, settings, provider certification, and visual/accessibility signoff each
  have explicit ship/no-ship gates.
- Added a Thunderbird-informed open-client production baseline and an
  implementation-ready shell contract that maps the left account rail, middle
  mailbox column, main reader, right app rail, command ownership, and collapse
  motion requirements to current Tapal code anchors and evidence gates.
- Added an end-to-end journey proof matrix to the Apple Mail/Tapal revamp plan
  so first launch, account setup, multi-account scope, daily triage, reading,
  composing, massive cleanup, unsubscribe/sender control, search, settings,
  privacy/AI, provider recovery, PIM modules, accessibility, and release
  evidence each have explicit user promises, required behavior, surfaces, and
  proof gates.
- Added a visual design-system contract to the Apple Mail/Tapal revamp plan,
  tying the logo-derived forest/cream/coral/blush/rust/umber palette,
  light/dark/high-contrast tokens, text/state/spacing/radius/density/type
  tokens, component states, icon rules, motion rules, and screenshot QA gates
  to `src/Tapal.UI/Styles/TapalTheme.axaml`.
- Tightened the Apple Mail/Tapal revamp plan's visual design-system contract
  with source-backed executive polish rules for exact brand-token semantics,
  typography and density, surface/elevation boundaries, icon grammar, motion,
  contrast/accessibility gates, and rejectable screenshot QA.
- Added a concrete implementation slice queue to the Apple Mail/Tapal revamp
  plan so shell ownership, pane collapse, first-run, Daily Brief, account
  setup, mailbox decisions, reader/composer parity, Cleaning Assistant,
  search/command, AI/privacy, settings, PIM modules, team boundaries, provider
  certification, release packaging, and final human UX audit now have ordered
  files/modules, acceptance criteria, and verification gates.
- Added a Contextual AI Trust and Approval contract to the Apple Mail/Tapal
  revamp plan, binding modern-client AI research to Tapal's local-first
  `Tapal.Ai` anchors, surface placement rules, AI card anatomy, data-movement
  modes, approval levels, implementation backlog, anti-patterns, and proof
  gates.
- Added a Team Mode and Enterprise Collaboration Boundary contract to the
  Apple Mail/Tapal revamp plan, defining how shared inboxes, assignment,
  internal comments, shared drafts/templates, collision/read status, workload,
  permissions, AI routing, audit, and compliance can ship without cluttering
  the solo executive mailbox.
- Added a Getting Started product-story and motion contract to the Apple
  Mail/Tapal revamp plan, specifying the first-run story architecture,
  diagram grammar, reduced-motion rules, copy hierarchy, resumable state
  machine, implementation slice, anti-regression rules, and human smoke proof
  needed to keep onboarding welcoming instead of technical.
- Added a Message List, Reader, and Action Surface contract to the Apple
  Mail/Tapal revamp plan, defining daily row scanning, selected-message action
  placement, reader trust bands, sender/list controls, action taxonomy, thread
  scope, bulk selection, disabled reasons, shared action descriptors, and proof
  gates for command/keyboard/accessibility parity.
- Added a current Tapal capability delta matrix to the Apple Mail/Tapal revamp
  plan, comparing modern-client expectations with existing Tapal anchors and
  required proof for shell/navigation, first-run/account setup, mailbox triage,
  Cleaning Assistant, search/command, reader/composer/follow-up, AI, PIM/right
  rail, settings/privacy/support, provider certification/release, and future
  team mode.
- Added a modern-client UX pattern library to the Apple Mail/Tapal revamp
  plan, translating Spark, Missive, Canary Mail, eM Client, Superhuman, Spike,
  Mailbird, and NN/g design psychology into Tapal implementation patterns for
  Attention-first Home, sender screening, progressive power, right-rail
  workspaces, commandable actions, contextual AI, cleanup lifecycle, classic
  mail depth, visible privacy, and guarded personalization.
- Added screen-archetype design briefs to the Apple Mail/Tapal revamp plan so
  Welcome, no-account Home, account setup, Daily Brief, account rail, mailbox
  column, reader, composer, Cleanup Cockpit, search/command, Settings,
  privacy/support/helpers, PIM modules, and failure states now define first
  impression, layout rhythm, primary focus, motion/feedback, anti-patterns, and
  proof before implementation signoff.
- Added a human UX smoke protocol to the Apple Mail/Tapal revamp plan, using
  NN/g task-scenario guidance to define realistic tester tasks, measurement
  notes, pass/fail signals, evidence gates, moderator rules, and privacy
  boundaries for first launch, account setup, multi-account scope, Daily Brief,
  reading, composing, Cleanup Cockpit, unsubscribe semantics, search/command,
  Settings, privacy/support/helpers, PIM modules, failure recovery, and
  keyboard/accessibility.
- Added a modern-client feature adoption decision table to the Apple
  Mail/Tapal revamp plan, turning Spark, Missive, Canary Mail, eM Client,
  Superhuman, Spike, and Mailbird capabilities into explicit Tapal
  `Adopt`, `Adapt`, `Defer`, or `Reject as default` decisions for focus inbox,
  multi-account scope, sender screening, cleanup, command/search, follow-up,
  composer acceleration, AI, privacy, PIM, rules, customization, team mode,
  integrations, read receipts, conversational mode, and autonomous AI actions.
- Added `docs/release/0.3.0-alpha-release-notes.md` with release notes,
  migration notes, known limitations, and the explicit provider certification
  status for the current alpha.
- Added root open-source governance files for license, contribution workflow,
  security reporting, conduct, and changelog.
- Centralized root .NET package versions in `Directory.Packages.props` and
  aligned assembly/MCP server metadata with the `0.3.0-alpha` release posture.
- Corrected release target metadata so Windows/Linux artifacts are described as
  current publish directories with installer/package wrappers pending.
- Added `docs/open-source-readiness-audit.md` as the working readiness map for
  public release.
- Added `scripts/check-public-tree.sh` to flag private/local files and generated
  outputs before publishing a public source tree.
- Added `scripts/export-public-tree.sh` to produce a sanitized public source
  export that passes the public-tree hygiene checker without deleting local
  development files.
- Extended the public-tree hygiene checker to flag nested `.git` metadata
  before source publication.
- Added `scripts/check-sensitive-content.sh` and wired public exports plus CI
  to scan candidate source trees for obvious tokens, private keys, and literal
  credential assignments.
- Added GitHub Actions CI for the .NET solution and legacy TypeScript reference,
  plus Dependabot coverage for actions, NuGet, and npm dependencies.
- Corrected legacy TypeScript reference docs so Outlook desktop scaffolding is
  clearly historical/out of scope and Linux contributors see the required
  `npm ci --force` install path.
- Added GitHub issue forms and a pull request template with privacy, safety, and
  verification prompts, consolidated CI, and ignored local assistant config
  files.

## 0.3.0-alpha - 2026-06-13

### Added

- .NET/Avalonia desktop mail client foundation.
- SQLite/FTS local mail, contact, calendar, raw MIME, and operation queue store.
- IMAP/SMTP/POP provider baseline with sync and queued operation replay.
- Gmail, Microsoft Graph, and DAV provider foundations behind gateway
  interfaces.
- Embedded local MCP server with stdio and loopback JSON-RPC transports,
  per-client tokens, policy gates, rate limits, and audit events.
- Calendar, contacts, local AI, MCP setup, settings, audit, and onboarding UI
  surfaces.
- Release readiness, packaging, crash-sanitization, and migration documentation
  foundations.

### Legacy

- Kept `apple-mail-mcp/` as the legacy TypeScript Apple Mail MCP reference
  implementation while the product center moves to the root .NET solution.
