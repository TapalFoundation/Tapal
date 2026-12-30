# Provider Stop Non-Marker Retention & Rollback Custody Policy (`D4` / `D4b` / `L1179` / `L1180` / `L1182`)

## 1. Explicit Non-Marker Architectural Disposition (`L1180`)

Tapal **explicitly declines** mutable issuer-row Stop markers (`UPDATE provider_content_fetch_tickets`) for Stop replay fencing.

Instead, Tapal uses:
- `0091_provider_content_stop_ordinary_retirement` compact tombstones (`provider_content_stop_retired_operations`, `provider_content_stop_retired_tokens`, and single-statement `provider_content_stop_ordinary_retirement_admissions`),
- `0123_stop_retention_and_vcard_origin_custody` `WITHOUT ROWID` `provider_content_fetch_tickets`, `provider_stop_retired_capacity_guard`, and `D4c` exact `DeleteLocalData` removal tombstones (`provider_content_stop_removal_tombstones`).

**Why:**
Because `provider_content_fetch_tickets` rows are never updated with mutable marker columns during ordinary Stop retirement, existing `draft_witness_provider_content_fetch_tickets_update*` and `generic_target_provider_content_fetch_tickets_update*` triggers never suffer collateral `is_current = 0` invalidation on unrelated pending `draft_publications` or `generic_blob_target_admissions` rows.

## 2. Finite Capacity & Whole-Operation 90-Day Retention (`D4b` / `L1175` / `L1179`)

- **Cutoff policy:** `SqliteLocalMailStore.RetireExpiredProviderContentStopOperationsAsync` captures one canonical UTC instant (`utcNow.ToUniversalTime()`) and computes `cutoffUtc = capturedUtc.AddDays(-90)`.
- **Whole-operation admission:** Only `Ready` rosters whose `created_at_utc`, `ready_at_utc`, and every ticket's `acknowledged_at_utc` are strictly `<= cutoffUtc` and terminal non-review-required (`AlreadyCommitted`, `PublicationCancelled`, `FetchCancelled`) are retired atomically.
- **No partial/malformed/future pruning:** `Unconfirmed`, `NotAttempted`, review-required (`Unknown`, `TicketMismatch`, `AlreadyHeld`, `AlreadyInactive`), future-timestamped, or incomplete rosters are never age-pruned. Any pending `account_removal_intents` row holds ordinary age retirement.
- **Finite capacity bounds:**
  - Live Stop journal: `4,096` tickets per account incarnation; `65,536` tickets global (`0089`).
  - Compact retired replay store: `4,096` tickets per account incarnation; `16,384` operations global; `65,536` tokens global (`0123`).
  - Account removal tombstones: `65,536` global (`0123`).
  - `PrepareProviderContentStopRosterWithRetentionAsync` checks live capacity after retention and refuses the entire new roster before any mutation when full (`provider_stop_live_capacity_full`). Raw tokens are released solely through `0123` `D4c` exact `DeleteLocalData`.

## 3. External Trusted Stop-History Backup-Rollback Fence (`L1182`)

Migration-prefix checks cannot detect restoration of a valid older SQLCipher database lacking newer Stop operations or compact/removal tombstones.

- `SqliteLocalMailStore.ComputeStopHistoryHeadSnapshotAsync` hashes the canonical ordered union of `provider_content_stop_operations`, `provider_content_stop_retired_operations`, and `provider_content_stop_removal_tombstones` with domain separator `tapal.stop-history-head.v1\n` and a monotonic generation equal to total entry count.
- `EvaluateStopHistoryRollbackFenceAsync` compares DB state against an external `IProviderContentStopHistoryHeadStore`:
  - Older DB generation or digest mismatch at equal generation -> `HeldBackupRollbackSuspected`.
  - Unreconciled divergence / missing trusted head (outside explicit empty-history bootstrap) -> `HeldExternalHeadUnreconciled`.
  - Invalid/tampered external head -> `HeldInvalidExternalHead`.
  - Stop admission refuses before mutation unless the fence returns `VerifiedCurrent` or `BootstrapEmptyHistory`.
- Encrypted backups remain protected at rest under SQLCipher; Stop replay/removal tombstones remain private encrypted database material and never release raw tokens except via `D4c` `DeleteLocalData`.
