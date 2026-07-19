# Phone Mailbox Shell

Date: 2026-07-19

> Resolution note (2026-07-20): the Android 16 KB blocker recorded in this
> historical slice is resolved by the CI-enforced APK/AAB work in
> `2026-07-20-android-16kb-page-compatibility.md`. Other remaining gates in this
> report are unchanged unless superseded by later evidence.

## Scope

This slice replaces the desktop-style mailbox arrangement on compact Android
and iOS viewports with one focused surface at a time. Desktop pane collapse,
resize, and restoration behavior remains unchanged.

Implemented:

- A dedicated compact Global Command Bar with Mail mode, centered search, and
  the current mode's primary action.
- Viewport-constrained command-bar measurement so Android cannot place the
  compose action beyond the clipped screen edge.
- A horizontal compact account switcher in the Conversation List.
- Inbox-first account switching when a concrete account provides an Inbox.
- A full-width compact Conversation List and full-width Content Workspace.
- First-press message navigation and an in-app `Back to conversations` action.
- Responsive view-model state that preserves desktop pane semantics when the
  viewport widens again.
- A concise phone Daily Brief that retains the sample-data boundary, top
  priority item, and actions while hiding secondary metrics and explanation.
- Phone reader reflow for sender metadata, message actions, attachments, and
  body content.
- A one-shot deferred-layout discovery hook. It unsubscribes after the mailbox
  controls exist and rearms only when deferred workspace visibility changes.
  This avoids continuous visual-tree polling and its Android ANR failure mode.

## Verification

- Android Release build: passed with zero errors. The two existing SkiaSharp
  Android 16 KB page-alignment warnings remain open.
- UI suite: 305 passed in 21 minutes 15 seconds.
- Unit suite: 140 passed.
- Integration suite: 223 passed.
- Architecture suite: 15 passed.
- Contract suite: 4 passed.
- Total automated tests: 687 passed, 0 failed, 0 skipped.
- Final focused responsive regression matrix: 4 passed after context-rail
  visibility alignment.
- `dotnet format Tapal.slnx --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed.

## Android Hands-On Smoke

Test environment:

- Pixel 9 Pro Android 15/API 35 arm64 emulator.
- 1280 x 2856 pixel portrait surface.
- Self-contained Android Release APK.
- Synthetic Sample Mail only. No real account, provider mutation, send,
  delete, unsubscribe, or authentication action was used.

Accepted flows:

- Cold-launched the Release APK and waited for the sample mailbox to settle.
- Confirmed Mail mode, search, and compose fit in the full-width command bar
  without clipping or overlap.
- Confirmed the account switcher, mailbox filters, concise Daily Brief, and at
  least three conversations are visible in the phone list surface.
- Pressed the first synthetic conversation once and confirmed the Conversation
  List is replaced by a full-width reader.
- Confirmed sender, subject, date, reply/reply-all/forward/archive/delete,
  message tools, body, and attachment actions fit without incoherent overlap.
- Used `Back to conversations` and confirmed the list state returns.
- Selected Sample Mail and confirmed the account opens Inbox with five visible
  messages and three unread, rather than inheriting an empty Archive view.

Evidence screenshots:

- Final compact list and command bar:
  `/private/tmp/tapal-phone-release-final.png`.
- Full-width reader after one press:
  `/private/tmp/tapal-phone-reader-accepted.png`.
- List restored through the in-app Back action:
  `/private/tmp/tapal-phone-list-restored.png`.
- Final Sample Mail Inbox state:
  `/private/tmp/tapal-phone-sample-inbox-final.png`.

## Remaining Gates

This slice does not claim mobile or application production readiness. Still
required:

- Continue reducing Android existing-mailbox background restoration time. The
  subsequent responsive-startup slice removes the reproduced startup and
  compact-reader ANRs by rendering before deferred mailbox work and yielding
  between stages. See `2026-07-19-android-responsive-startup.md`.
- Resolve SkiaSharp native Android 16 KB page alignment before Android 16 is a
  supported release target.
- Repeat the mailbox interaction matrix on physical Android phones and tablets,
  iPhone, and iPad.
- Add automated native touch/UI coverage for list, reader, Back, account
  switch, search, and compose across supported compact resolutions.
- Complete native notification, OAuth callback, safe file handoff,
  accessibility, background execution, signing, entitlement, and store-release
  gates documented by the production execution plan.
