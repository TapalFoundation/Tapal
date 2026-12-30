/* SPDX-License-Identifier: Apache-2.0
 * Copyright 2026 Tapal contributors.
 * Application ABI. All SQLite layouts come from the SAME producer sqlite3.h.
 */
#ifndef TAPAL_RECOVERY_NAMESPACE_H
#define TAPAL_RECOVERY_NAMESPACE_H
#include "tapal_recovery_members.h"
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
struct tapal_recovery_namespace_exports_v1 {
    struct tapal_recovery_exports_v1 members;
    uint64_t vfs_find, vfs_register, vfs_unregister;
};
typedef int32_t (*tapal_recovery_source_current_v1)(uint64_t context, uint64_t actual_namespace);
typedef int32_t (*tapal_recovery_source_charge_v1)(uint64_t context, uint64_t actual_namespace, uint64_t bytes);
struct tapal_recovery_namespace_source_v1 {
    uint64_t context, require_current, charge;
    uint64_t main_bytes, main_length, wal_bytes, wal_length;
    int32_t wal_present, reserved;
};
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_namespace_measure_v1(uint64_t *bytes);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_namespace_reserve_v1(
    const struct tapal_recovery_namespace_exports_v1 *exports,
    const struct tapal_recovery_namespace_source_v1 *source, uint64_t charged_bytes,
    struct tapal_recovery_namespace_v1 **actual_output);
/* Names are copies of the actual retained registration outputs, never authority. */
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_namespace_names_v1(
    struct tapal_recovery_namespace_v1 *actual, uint8_t *database, uint32_t database_capacity,
    uint8_t *vfs, uint32_t vfs_capacity);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_namespace_retire_v1(struct tapal_recovery_namespace_v1 *actual);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_namespace_destroy_v1(struct tapal_recovery_namespace_v1 *actual);
/* Internal same-source entry frames. Only the actual ledger producer calls
 * these; a foreign exported boolean/task/DTO is not an entry or close grant. */
int32_t tapal_recovery_namespace_enter_sdk_v1(struct tapal_recovery_namespace_v1 *actual,
    struct tapal_recovery_member_ledger_v1 *ledger);
int32_t tapal_recovery_namespace_leave_sdk_v1(struct tapal_recovery_namespace_v1 *actual,
    struct tapal_recovery_member_ledger_v1 *ledger);
int32_t tapal_recovery_namespace_enter_native_v1(struct tapal_recovery_namespace_v1 *actual,
    struct tapal_recovery_member_ledger_v1 *ledger, uint32_t member, uint64_t generation, int32_t retirement);
int32_t tapal_recovery_namespace_leave_native_v1(struct tapal_recovery_namespace_v1 *actual,
    struct tapal_recovery_member_ledger_v1 *ledger);
int32_t tapal_recovery_namespace_unbind_retired_ledger_v1(struct tapal_recovery_namespace_v1 *actual,
    struct tapal_recovery_member_ledger_v1 *ledger);
#ifdef __cplusplus
}
#endif
#endif
