# Cleaning Assistant Million-Message Progress And Cancellation

Date: 2026-08-03

## Scope

This evidence covers the interactive Cleaning Assistant scan path against an
isolated encrypted local store containing one million synthetic message
summaries. It verifies bounded paging, visible count-only progress, responsive
cancellation, discarded partial results, and the absence of provider or mail
mutation during scanning.

No personal mailbox, provider account, credential, message body, or external
service was used or changed. This does not certify live-provider mutation,
RFC 8058 unsubscribe, complete million-message wall-clock performance on every
supported device, or VoiceOver comprehension.

## Implementation

- Raised the interactive scan ceiling from 250,000 to 1,000,000 messages while
  retaining bounded 5,000-message store pages and bounded output groups.
- Added typed progress containing the available count, scanned count, and safe
  header count. Progress is reported every 500 messages and at page boundaries.
- Runs the scan away from the UI thread so navigation, status, and Stop remain
  responsive during encrypted database work.
- Added one active scan cancellation owner and rejected duplicate scans.
- Added labelled **Stop Scan** controls to the Cleaning Assistant workspace and
  Settings > Cleanup. **Scan** is hidden while work is active.
- Cancellation checks occur at page and message boundaries. A cancelled scan
  does not replace the cleanup candidate index or publish partial groups.
- The cancelled state explicitly says that the partial scan was discarded and
  no mail changed, and offers **Scan Again**.
- Extended the maintained macOS accessibility patch and managed bridge with
  state-aware cancel actions for the workspace and Settings.

## Automated Verification

| Gate | Result |
| --- | --- |
| Cleaning Assistant scale integration tests | 7 passed |
| Focused cleanup/native UI tests | 6 passed |
| Earlier focused cleanup UI tranche | 7 passed |
| macOS packaging/native-patch unit tests | 10 passed |
| Release `osx-arm64` build | Passed with 0 warnings and 0 errors |
| Fresh pinned Avalonia 11.3.16 native build | Passed |
| Shipping assembly policy | Passed |
| Strict deep local signature | Passed |
| Packaged macOS launch/native-render/AX/resource smoke | Passed: 102,458,024 managed bytes and 493,420,544 working-set bytes |

The scale suite completes 100,000-, 250,000-, and 1,000,000-message scans. A
separate synthetic million-message cancellation test stops after 10,000
messages, observes two bounded store pages, and proves that no partial candidate
index is committed.

## Human-Style Packaged macOS Verification

Computer Use operated the corrected self-contained `osx-arm64` package with an
isolated `TAPAL_HOME` and one million synthetic encrypted summaries:

1. Opened Cleaning Assistant while the local store reported 1,000,006 available
   messages.
2. Started a scan and confirmed that the central **Scan** command disappeared
   while the labelled **Stop Scan** action remained available.
3. Observed live count-only progress: 500 of 1,000,000 local messages scanned
   and 500 safe header sets inspected.
4. Used **Stop Scan** while work was active. The packaged UI remained operable
   and reached its terminal cancelled state in approximately 1.4 seconds.
5. Confirmed the result explained that the partial scan was discarded, no mail
   changed, and **Scan Again** was available.
6. Confirmed that no partial cleanup groups were published.

The initial encrypted count and first page took approximately 20 to 25 seconds
on this synthetic one-million-row profile before numeric progress appeared.
The UI stayed responsive and Stop was available during that preparation phase.

Visual evidence:

- `images/native-mobile-2026-08-02/36-macos-cleaning-million-progress.jpg`
- `images/native-mobile-2026-08-02/37-macos-cleaning-million-stopped.jpg`

## Artifact Identity

- Tapal executable SHA-256:
  `195199c3aa84a957808a4057e1643845974ddf4165629a53c10a22fcafdeb480`
- Patched Avalonia Native SHA-256:
  `da0c77d41015536513c106dea320f3e4a213ed3e445b9f43418214f8206c1902`
- Notification bridge SHA-256:
  `9c7d0dbe85f6cb86788b64f7319208345881378c412a26a891f11446c041d348`

## Remaining Boundary

CP-013 remains `Partial`. The local scan engine and packaged interactive
million-message progress/cancellation path are now implemented and evidenced.
Remaining work includes approved live-provider batch execution and active-lease
timing, RFC 8058 unsubscribe eligibility and outcomes, complete per-account
provider mutation receipts and recovery, full-scan performance certification
on every supported device class, and complete keyboard/VoiceOver comprehension.
