# Local Import Picker, Rollback, And Persistence

Date: 2026-08-03

## Scope

This evidence covers the packaged macOS Support workflow for choosing a local
mail export, importing one synthetic EML message, reviewing a selective
rollback, removing only the owned local item, and verifying the result after
restart. No personal mailbox, provider account, credential, or external source
was used or changed.

This is focused local evidence. It does not certify physical disk-full,
permission-loss, process-kill, large-export, provider, or complete VoiceOver
behavior.

## Implementation

- Added labelled **Choose File** and **Choose Folder** controls beside the
  optional source-path field in Settings > Support.
- The controls use Avalonia's system storage provider and constrain the file
  picker to EML, EMLX, MBOX, vCard, and all-file fallback choices.
- The maintained macOS native accessibility bridge exposes both picker actions
  as state-aware native children.
- Picker status and audit copy report only the source kind; the chosen local
  path is not copied into status or audit text.
- `DeleteMessagesAsync` now recalculates affected folder total and unread
  counters inside the same SQLite transaction as message deletion. This fixes
  a stale account-rail count discovered during restart testing.

## Automated Verification

| Gate | Result |
| --- | --- |
| Focused rollback integration test | 1 passed |
| Complete `ImportParityTests` class | 14 passed |
| macOS packaging/native-patch unit tests | 10 passed |
| Focused Support/native-action UI test | 1 passed |
| Shipping assembly policy | Passed |
| Strict deep local signature | Passed |
| Packaged macOS launch/native-render/AX/resource smoke | Passed on the corrected package: 102,457,896 managed bytes and 493,486,080 working-set bytes |

The rollback integration test now asserts a folder total of one before
rollback and zero after rollback. The complete import-parity class covers
Apple Mail and Thunderbird legacy pre-namespace ID adoption as well as current
deterministic namespaced IDs.

## Human-Style Packaged macOS Verification

Computer Use operated the self-contained `osx-arm64` package with an isolated
`TAPAL_HOME` and a 456-byte synthetic `board-update.eml` fixture:

1. Entered Sample Mail and opened Settings > Support.
2. Confirmed native accessibility actions for **Choose local import file** and
   **Choose local import folder**.
3. Opened the macOS system file picker, navigated to the synthetic EML by
   keyboard, and selected it.
4. Ran **Import EML**. Tapal reported one imported message, zero exact
   duplicates, zero same-ID conflicts, and zero malformed or unreadable files.
5. Reached **Review Rollback** through keyboard navigation and confirmed that
   the run owned one local message and no contacts, rules, or identities.
6. Confirmed **Remove Owned Items**. Tapal reported one removed item, zero
   already absent items, and zero preserved changed items; it also stated that
   the source and provider accounts were unchanged.
7. Returned to Mail and observed **Imported Mail - 0 messages**.
8. Quit and relaunched with the same isolated profile. **Imported Mail - 0
   messages** remained, proving that corrected folder counts persisted.

Visual evidence:

- `images/native-mobile-2026-08-02/32-macos-import-rollback-review.jpg`
- `images/native-mobile-2026-08-02/33-macos-import-rollback-complete.jpg`
- `images/native-mobile-2026-08-02/34-macos-import-zero-after-rollback.jpg`
- `images/native-mobile-2026-08-02/35-macos-import-zero-after-restart.jpg`

## Artifact Identity

- Tapal executable SHA-256:
  `5ef2694d4a2ae65a4628cb3270940fc5c856abf9f250d4adb52430227f95d91b`
- Patched Avalonia Native SHA-256:
  `8321dec9f518dcc0f21578ed2ce8c48dcc472cc7043629a219943ea773a8f59d`
- Notification bridge SHA-256:
  `9c7d0dbe85f6cb86788b64f7319208345881378c412a26a891f11446c041d348`

## Remaining Boundary

CP-026 remains `Partial`. Remaining certification includes physical-volume
permission and capacity faults, process termination during each import type,
large-export continuation, all five routes in the current package, and a
complete VoiceOver comprehension/focus matrix. The legacy pre-namespace ID
behavior is now implemented and source-tested and is no longer an undefined
migration item.
