/* SPDX-License-Identifier: Apache-2.0
 * Copyright 2026 Tapal contributors.
 * Fixed application ABI only. SQLite layouts remain in the producer-qualified
 * native sqlite3.h consumed by the implementation. This is not a source grant.
 */
#ifndef TAPAL_RECOVERY_MEMBERS_H
#define TAPAL_RECOVERY_MEMBERS_H
#include <stdint.h>
#if defined(_WIN32)
#define TAPAL_RECOVERY_EXPORT __declspec(dllexport)
#elif defined(__GNUC__) || defined(__clang__)
#define TAPAL_RECOVERY_EXPORT __attribute__((visibility("default")))
#else
#define TAPAL_RECOVERY_EXPORT
#endif
#ifdef __cplusplus
extern "C" {
#endif

/* The internal same-module source owner fills these exact slots. There is no
 * public managed handle/export adoption route. The native ledger never loads an
 * engine, chooses a VFS, obtains an original filename or issues a key. */
enum tapal_recovery_export_slot_v1 {
    TAPAL_RECOVERY_OPEN_V2 = 0, TAPAL_RECOVERY_PREPARE_V3 = 1,
    TAPAL_RECOVERY_CLOSE = 2, TAPAL_RECOVERY_CLOSE_V2 = 3,
    TAPAL_RECOVERY_FINALIZE = 4, TAPAL_RECOVERY_CREATE_FUNCTION_V2 = 5,
    TAPAL_RECOVERY_USER_DATA = 6, TAPAL_RECOVERY_RESULT_ERROR = 7,
    TAPAL_RECOVERY_EXPORT_COUNT = 8
};
struct tapal_recovery_exports_v1 { uint64_t addresses[TAPAL_RECOVERY_EXPORT_COUNT]; };
struct tapal_recovery_member_ledger_v1;

/* These functions are internal native composition reaches, not exported
 * certificates. Their actual VFS/namespace producer must own the registration,
 * copied source and concrete file/map/SHM/temp outputs. No caller bool or generic
 * callback may implement this boundary. The source producer is a prerequisite
 * of this staged owner unit; it has not been fabricated here. */
struct tapal_recovery_namespace_v1;
int32_t tapal_recovery_namespace_require_current_v1(struct tapal_recovery_namespace_v1 *actual);
int32_t tapal_recovery_namespace_bind_member_ledger_v1(
    struct tapal_recovery_namespace_v1 *actual, struct tapal_recovery_member_ledger_v1 *ledger,
    const struct tapal_recovery_exports_v1 *actual_exports);
int32_t tapal_recovery_namespace_require_member_open_v1(
    struct tapal_recovery_namespace_v1 *actual, struct tapal_recovery_member_ledger_v1 *ledger,
    uint32_t member, uint64_t generation, const uint8_t *filename,
    const uint8_t *vfs_name, int32_t flags);
int32_t tapal_recovery_namespace_require_closed_member_v1(
    struct tapal_recovery_namespace_v1 *actual, struct tapal_recovery_member_ledger_v1 *ledger,
    uint32_t member, uint64_t generation);
int32_t tapal_recovery_namespace_require_retired_v1(
    struct tapal_recovery_namespace_v1 *actual, struct tapal_recovery_member_ledger_v1 *ledger);

TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_measure_v1(uint32_t databases,
    uint32_t statements, uint64_t *explicit_bytes);
/* The exact preheld native output is set immediately after allocation, before
 * any subsequent validation. explicit_bytes has been charged by the actual
 * Registry owner before reserve; it is not a process/native-library heap cap. */
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_reserve_v1(
    const struct tapal_recovery_exports_v1 *actual_exports,
    struct tapal_recovery_namespace_v1 *actual_namespace, uint32_t databases,
    uint32_t statements, uint64_t explicit_bytes,
    struct tapal_recovery_member_ledger_v1 **actual_output);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_admit_v1(
    struct tapal_recovery_member_ledger_v1 *actual, uint32_t member,
    uint32_t parent, uint64_t parent_generation, uint64_t *actual_generation);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_enter_sdk_v1(
    struct tapal_recovery_member_ledger_v1 *actual);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_leave_sdk_v1(
    struct tapal_recovery_member_ledger_v1 *actual);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_open_v1(
    struct tapal_recovery_member_ledger_v1 *actual, uint32_t member,
    uint64_t generation, const uint8_t *copied_filename, const uint8_t *owned_vfs_name,
    int32_t flags, uint64_t *actual_raw, int32_t *actual_sql_code);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_prepare_v1(
    struct tapal_recovery_member_ledger_v1 *actual, uint32_t member,
    uint64_t generation, const uint8_t *owned_sql, int32_t bytes, uint32_t flags,
    uint64_t *actual_raw, int32_t *actual_sql_code, int32_t *actual_tail_bytes);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_close_v1(
    struct tapal_recovery_member_ledger_v1 *actual, uint32_t member,
    uint64_t generation, int32_t close_v2, int32_t *actual_sql_code);
/* Commands inspect the actual retained native receiver, not a submitted fact.
 * consume_storage is reached only after the exact private SDK retirement
 * producer succeeded, through the signed bridge's member/owner roster. */
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_require_destroyed_v1(
    struct tapal_recovery_member_ledger_v1 *actual, uint32_t member, uint64_t generation);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_consume_storage_v1(
    struct tapal_recovery_member_ledger_v1 *actual, uint32_t member, uint64_t generation);
/* close caches one attempt, including uncertainty; destroy is separate and is
 * permitted only after ledger close AND actual namespace retirement. The managed
 * preheld destroy receiver must prevent re-entry after any unknown native return. */
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_close_ledger_v1(
    struct tapal_recovery_member_ledger_v1 *actual);
TAPAL_RECOVERY_EXPORT int32_t tapal_recovery_members_destroy_ledger_v1(
    struct tapal_recovery_member_ledger_v1 *actual);
#ifdef __cplusplus
}
#endif
#endif
