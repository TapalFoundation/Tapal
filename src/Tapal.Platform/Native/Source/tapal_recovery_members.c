/* SPDX-License-Identifier: Apache-2.0
 * Copyright 2026 Tapal contributors.
 * Source only: the actual producer-qualified SQLite header and native namespace
 * implementation are required composition inputs. No stock/default VFS fallback.
 */
#include "tapal_recovery_namespace.h"
#include "tapal_sqlite_vfs_abi.h"
#include <stddef.h>
#include <stdlib.h>
#include <string.h>
#include <stdatomic.h>
#include <limits.h>

#if defined(_MSC_VER)
#define TAPAL_THREAD_LOCAL __declspec(thread)
#else
#define TAPAL_THREAD_LOCAL _Thread_local
#endif
static TAPAL_THREAD_LOCAL unsigned char current_thread_identity;
static TAPAL_THREAD_LOCAL struct tapal_recovery_member_ledger_v1 *current_sdk_owner;

enum { HELD = -1, INVALID = -2, CAPACITY = -3 };
typedef int (SQLITE_APICALL *open_fn)(const char *, sqlite3 **, int, const char *);
typedef int (SQLITE_APICALL *prepare_fn)(sqlite3 *, const char *, int, unsigned int, sqlite3_stmt **, const char **);
typedef int (SQLITE_APICALL *close_fn)(sqlite3 *);
typedef int (SQLITE_APICALL *finalize_fn)(sqlite3_stmt *);
typedef int (SQLITE_APICALL *function_fn)(sqlite3 *, const char *, int, int, void *,
    void (SQLITE_CALLBACK *)(sqlite3_context *, int, sqlite3_value **),
    void (SQLITE_CALLBACK *)(sqlite3_context *, int, sqlite3_value **),
    void (SQLITE_CALLBACK *)(sqlite3_context *), void (SQLITE_CALLBACK *)(void *));
typedef void *(SQLITE_APICALL *user_data_fn)(sqlite3_context *);
typedef void (SQLITE_APICALL *result_error_fn)(sqlite3_context *, const char *, int);

struct member {
    struct tapal_recovery_member_ledger_v1 *owner;
    uint64_t generation, parent_generation;
    uint32_t index, parent;
    void *raw;
    int admitted, statement, factory_attempted, factory_returned;
    int factory_code, factory_failure;
    int close_attempted, close_returned, close_code, close_v2;
    int sentinel_attempted, sentinel_established, destructor_returned;
    int callback_active, consumed;
};
struct tapal_recovery_member_ledger_v1 {
    atomic_flag gate;
    struct tapal_recovery_namespace_v1 *namespace_owner;
    open_fn open;
    prepare_fn prepare;
    close_fn close, close_v2;
    finalize_fn finalize;
    function_fn create_function;
    user_data_fn user_data;
    result_error_fn result_error;
    uint32_t databases, statements, count;
    uint64_t explicit_bytes;
    void *sdk_thread;
    int sdk_active, native_active, closing, close_attempted, close_result, first_failure, retirement_failure;
    struct member members[];
};

static void lock_ledger(struct tapal_recovery_member_ledger_v1 *owner) {
    while (atomic_flag_test_and_set_explicit(&owner->gate, memory_order_acquire)) { }
}
static void unlock_ledger(struct tapal_recovery_member_ledger_v1 *owner) {
    atomic_flag_clear_explicit(&owner->gate, memory_order_release);
}
static int hold(struct tapal_recovery_member_ledger_v1 *owner, int code) {
    if (!owner->first_failure) owner->first_failure = code ? code : HELD;
    return owner->first_failure;
}
static int retirement_hold(struct tapal_recovery_member_ledger_v1 *owner, int code) {
    if (!owner->retirement_failure) owner->retirement_failure = code ? code : HELD;
    return hold(owner, owner->retirement_failure);
}
static struct member *require_member(struct tapal_recovery_member_ledger_v1 *owner,
    uint32_t index, uint64_t generation) {
    if (index >= owner->count) return NULL;
    struct member *actual = &owner->members[index];
    return actual->admitted && !actual->consumed && actual->generation == generation ? actual : NULL;
}
static int native_begin(struct tapal_recovery_member_ledger_v1 *owner, int factory) {
    if (owner->first_failure || owner->native_active ||
        (owner->sdk_active && owner->sdk_thread != &current_thread_identity) ||
        (factory && (owner->closing || !owner->sdk_active))) return HELD;
    owner->native_active = 1;
    return 0;
}
static void SQLITE_CALLBACK sentinel_scalar(sqlite3_context *context, int argc, sqlite3_value **argv) {
    (void)argc; (void)argv;
    /* user_data is reached through the exact same engine as this context. The
     * matching function table is retained by the member's actual owner. */
    /* This callback is not a public managed delegate and performs no host action.
     * Its registration is zero-argument/private; reaching it is an error. */
    struct tapal_recovery_member_ledger_v1 *owner = current_sdk_owner;
    if (!owner) return; /* No function-pointer discovery or foreign engine call. */
    struct member *actual = (struct member *)owner->user_data(context);
    lock_ledger(owner);
    int matched = 0;
    for (uint32_t i = 0; i < owner->databases; i++)
        if (&owner->members[i] == actual && actual->admitted && !actual->consumed) { matched = 1; break; }
    if (matched) actual->callback_active++;
    else hold(owner, HELD);
    unlock_ledger(owner);
    if (matched) owner->result_error(context, "Private recovery retirement function.", -1);
    lock_ledger(owner);
    if (matched) actual->callback_active--;
    unlock_ledger(owner);
}
static void SQLITE_CALLBACK sentinel_destroy(void *context) {
    struct member *actual = (struct member *)context;
    struct tapal_recovery_member_ledger_v1 *owner = actual->owner;
    lock_ledger(owner);
    actual->callback_active++;
    /* Failed/replaced registration can also run this destructor. It does not
     * establish destruction unless the successful sentinel AND actual close
     * return/all actual children/native calls also pass require_destroyed. */
    if (actual->destructor_returned) retirement_hold(owner, HELD);
    actual->destructor_returned = 1;
    actual->callback_active--;
    unlock_ledger(owner);
}

int32_t tapal_recovery_members_measure_v1(uint32_t databases, uint32_t statements, uint64_t *bytes) {
    if (!bytes || !databases || !statements || statements > UINT32_MAX - databases) return INVALID;
    uint64_t count = (uint64_t)databases + statements;
    if (count > (SIZE_MAX - sizeof(struct tapal_recovery_member_ledger_v1)) / sizeof(struct member)) return CAPACITY;
    *bytes = (uint64_t)sizeof(struct tapal_recovery_member_ledger_v1) + count * sizeof(struct member);
    return 0;
}
int32_t tapal_recovery_members_reserve_v1(const struct tapal_recovery_exports_v1 *exports,
    struct tapal_recovery_namespace_v1 *namespace_owner, uint32_t databases,
    uint32_t statements, uint64_t charged_bytes, struct tapal_recovery_member_ledger_v1 **output) {
    uint64_t bytes = 0;
    if (!output) return INVALID;
    *output = NULL;
    int rc = tapal_recovery_members_measure_v1(databases, statements, &bytes);
    if (rc || charged_bytes != bytes || !namespace_owner || !exports) return rc ? rc : INVALID;
    for (uint32_t i = 0; i < TAPAL_RECOVERY_EXPORT_COUNT; i++)
        if (!exports->addresses[i] || exports->addresses[i] > UINTPTR_MAX) return INVALID;
    if (tapal_recovery_namespace_require_current_v1(namespace_owner)) return HELD;
    struct tapal_recovery_member_ledger_v1 *owner = calloc(1, (size_t)bytes);
    *output = owner; /* Actual receiver precedes every later validation/effect. */
    if (!owner) return CAPACITY;
    owner->gate = (atomic_flag)ATOMIC_FLAG_INIT;
    owner->namespace_owner = namespace_owner; owner->databases = databases;
    owner->statements = statements; owner->count = databases + statements; owner->explicit_bytes = bytes;
    owner->open = (open_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_OPEN_V2];
    owner->prepare = (prepare_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_PREPARE_V3];
    owner->close = (close_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_CLOSE];
    owner->close_v2 = (close_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_CLOSE_V2];
    owner->finalize = (finalize_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_FINALIZE];
    owner->create_function = (function_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_CREATE_FUNCTION_V2];
    owner->user_data = (user_data_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_USER_DATA];
    owner->result_error = (result_error_fn)(uintptr_t)exports->addresses[TAPAL_RECOVERY_RESULT_ERROR];
    /* The real namespace producer must compare this whole table with its own
     * actual same-engine acquisition before recording this ledger association. */
    rc = tapal_recovery_namespace_bind_member_ledger_v1(namespace_owner, owner, exports);
    if (rc) { lock_ledger(owner); hold(owner, rc); unlock_ledger(owner); return rc; }
    return 0;
}
int32_t tapal_recovery_members_admit_v1(struct tapal_recovery_member_ledger_v1 *owner,
    uint32_t index, uint32_t parent, uint64_t parent_generation, uint64_t *generation) {
    if (!owner || !generation) return INVALID;
    *generation = 0;
    if (tapal_recovery_namespace_require_current_v1(owner->namespace_owner)) return HELD;
    lock_ledger(owner);
    int rc = 0;
    if (owner->closing || owner->first_failure || owner->native_active || owner->sdk_active || index >= owner->count) rc = HELD;
    else {
        struct member *actual = &owner->members[index];
        int statement = index >= owner->databases;
        struct member *database = statement ? require_member(owner, parent, parent_generation) : NULL;
        if ((actual->admitted && !actual->consumed) || actual->generation == UINT64_MAX ||
            (statement && (!database || database->statement || !database->factory_returned ||
                !database->raw || database->close_attempted || database->factory_failure))) rc = HELD;
        else {
            uint64_t next = actual->generation + 1;
            memset(actual, 0, sizeof(*actual));
            actual->owner = owner; actual->index = index; actual->generation = next;
            actual->parent = parent; actual->parent_generation = parent_generation;
            actual->statement = statement; actual->admitted = 1;
            *generation = next;
        }
    }
    unlock_ledger(owner); return rc;
}
int32_t tapal_recovery_members_enter_sdk_v1(struct tapal_recovery_member_ledger_v1 *owner) {
    if (!owner || tapal_recovery_namespace_require_current_v1(owner->namespace_owner)) return HELD;
    lock_ledger(owner);
    int rc = 0;
    if (owner->closing || owner->first_failure || owner->sdk_active || owner->native_active) rc = HELD;
    else if (current_sdk_owner) rc = HELD;
    else { owner->sdk_thread = &current_thread_identity; owner->sdk_active = 1; current_sdk_owner = owner; }
    unlock_ledger(owner);
    if (!rc) {
        rc = tapal_recovery_namespace_enter_sdk_v1(owner->namespace_owner, owner);
        if (rc) { lock_ledger(owner); retirement_hold(owner, rc); unlock_ledger(owner); }
    }
    return rc;
}
int32_t tapal_recovery_members_leave_sdk_v1(struct tapal_recovery_member_ledger_v1 *owner) {
    if (!owner) return INVALID;
    int joined = tapal_recovery_namespace_leave_sdk_v1(owner->namespace_owner, owner);
    lock_ledger(owner);
    int rc = joined ? retirement_hold(owner, joined) : 0;
    if (rc || !owner->sdk_active || owner->sdk_thread != &current_thread_identity ||
        current_sdk_owner != owner || owner->native_active) rc = retirement_hold(owner, HELD);
    else { owner->sdk_active = 0; owner->sdk_thread = NULL; current_sdk_owner = NULL; }
    unlock_ledger(owner); return rc;
}
int32_t tapal_recovery_members_open_v1(struct tapal_recovery_member_ledger_v1 *owner,
    uint32_t index, uint64_t generation, const uint8_t *filename, const uint8_t *vfs_name,
    int32_t flags, uint64_t *raw_output, int32_t *sql_code) {
    if (!owner || !raw_output || !sql_code) return INVALID;
    *raw_output = 0; *sql_code = SQLITE_ERROR;
    if (flags != (SQLITE_OPEN_READONLY | SQLITE_OPEN_PRIVATECACHE) || !filename || !vfs_name ||
        tapal_recovery_namespace_require_member_open_v1(owner->namespace_owner, owner, index,
            generation, filename, vfs_name, flags)) return HELD;
    lock_ledger(owner);
    struct member *actual = require_member(owner, index, generation);
    int rc = !actual || actual->statement || actual->factory_attempted ? HELD : native_begin(owner, 1);
    if (rc) { unlock_ledger(owner); return rc; }
    actual->factory_attempted = 1;
    unlock_ledger(owner);
    int entry = tapal_recovery_namespace_enter_native_v1(owner->namespace_owner, owner, index, generation, 0);
    if (entry) { lock_ledger(owner); actual->factory_returned = 1; actual->factory_code = SQLITE_ERROR;
        owner->native_active = 0; hold(owner, entry); unlock_ledger(owner); return entry; }
    sqlite3 *database = NULL;
    int result = owner->open((const char *)filename, &database, flags, (const char *)vfs_name);
    lock_ledger(owner);
    actual->raw = database; actual->factory_code = result; actual->factory_returned = 1;
    *raw_output = (uint64_t)(uintptr_t)database; *sql_code = result;
    actual->sentinel_attempted = database != NULL;
    unlock_ledger(owner);
    int registration = SQLITE_OK;
    if (database) registration = owner->create_function(database, "tapal_private_recovery_retirement_v1",
        0, SQLITE_UTF8 | SQLITE_DIRECTONLY, actual, sentinel_scalar, NULL, NULL, sentinel_destroy);
    int settlement = tapal_recovery_namespace_leave_native_v1(owner->namespace_owner, owner);
    lock_ledger(owner);
    if (settlement) retirement_hold(owner, settlement);
    if (database && registration == SQLITE_OK && !actual->destructor_returned) actual->sentinel_established = 1;
    else if (database) actual->factory_failure = HELD;
    owner->native_active = 0;
    int completed = settlement || (database && !actual->sentinel_established) ? HELD : 0;
    unlock_ledger(owner);
    return completed;
}
int32_t tapal_recovery_members_prepare_v1(struct tapal_recovery_member_ledger_v1 *owner,
    uint32_t index, uint64_t generation, const uint8_t *sql, int32_t bytes, uint32_t flags,
    uint64_t *raw_output, int32_t *sql_code, int32_t *tail_bytes) {
    if (!owner || !raw_output || !sql_code || !tail_bytes || bytes < 0 || (!sql && bytes)) return INVALID;
    *raw_output = 0; *sql_code = SQLITE_ERROR; *tail_bytes = 0;
    lock_ledger(owner);
    struct member *actual = require_member(owner, index, generation);
    struct member *parent = actual ? require_member(owner, actual->parent, actual->parent_generation) : NULL;
    int rc = !actual || !actual->statement || actual->factory_attempted || !parent ||
        parent->close_attempted || !parent->raw || parent->factory_failure ? HELD : native_begin(owner, 1);
    if (rc) { unlock_ledger(owner); return rc; }
    actual->factory_attempted = 1;
    unlock_ledger(owner);
    int entry = tapal_recovery_namespace_enter_native_v1(owner->namespace_owner, owner,
        actual->parent, actual->parent_generation, 0);
    if (entry) { lock_ledger(owner); actual->factory_returned = 1; actual->factory_code = SQLITE_ERROR;
        owner->native_active = 0; hold(owner, entry); unlock_ledger(owner); return entry; }
    sqlite3_stmt *statement = NULL; const char *tail = NULL;
    int result = owner->prepare((sqlite3 *)parent->raw, (const char *)sql, bytes, flags, &statement, &tail);
    int settlement = tapal_recovery_namespace_leave_native_v1(owner->namespace_owner, owner);
    lock_ledger(owner);
    if (settlement) rc = retirement_hold(owner, settlement);
    actual->raw = statement; actual->factory_code = result; actual->factory_returned = 1;
    *raw_output = (uint64_t)(uintptr_t)statement; *sql_code = result;
    uintptr_t first = (uintptr_t)sql, last = (uintptr_t)tail;
    if (last && (last < first || last - first > (uintptr_t)bytes)) rc = hold(owner, HELD);
    else *tail_bytes = tail ? bytes - (int32_t)(last - first) : 0;
    owner->native_active = 0;
    unlock_ledger(owner); return rc;
}
int32_t tapal_recovery_members_close_v1(struct tapal_recovery_member_ledger_v1 *owner,
    uint32_t index, uint64_t generation, int32_t close_v2, int32_t *sql_code) {
    if (!owner || !sql_code || (close_v2 != 0 && close_v2 != 1)) return INVALID;
    *sql_code = SQLITE_ERROR;
    lock_ledger(owner);
    struct member *actual = require_member(owner, index, generation);
    if (!actual) { unlock_ledger(owner); return HELD; }
    if (actual->close_attempted) {
        int rc = actual->close_returned ? 0 : HELD;
        *sql_code = actual->close_code; unlock_ledger(owner); return rc;
    }
    /* Retirement still proceeds after a body failure, but cannot race an active
     * call. Do not use native_begin's body-admission first_failure gate here. */
    if (owner->native_active || owner->sdk_active) { unlock_ledger(owner); return HELD; }
    actual->close_attempted = 1; actual->close_v2 = close_v2; owner->native_active = 1;
    int attempted = actual->factory_attempted, returned = actual->factory_returned;
    void *raw = actual->raw;
    int statement = actual->statement, sentinel = actual->sentinel_established;
    unlock_ledger(owner);
    int entry = tapal_recovery_namespace_enter_native_v1(owner->namespace_owner, owner, index, generation, 1);
    if (entry) { lock_ledger(owner); owner->native_active = 0; retirement_hold(owner, entry); unlock_ledger(owner); return entry; }
    int result = SQLITE_OK;
    if (attempted && !returned) result = SQLITE_ERROR;
    else if (raw) result = statement ? owner->finalize((sqlite3_stmt *)raw)
        : (close_v2 && sentinel ? owner->close_v2((sqlite3 *)raw) : owner->close((sqlite3 *)raw));
    int settlement = tapal_recovery_namespace_leave_native_v1(owner->namespace_owner, owner);
    lock_ledger(owner);
    if (settlement) retirement_hold(owner, settlement);
    actual->close_code = result; actual->close_returned = !attempted || returned;
    *sql_code = result; owner->native_active = 0;
    int rc = settlement || !actual->close_returned || (!statement && result != SQLITE_OK) ? retirement_hold(owner, HELD) : 0;
    unlock_ledger(owner); return rc;
}
int32_t tapal_recovery_members_require_destroyed_v1(struct tapal_recovery_member_ledger_v1 *owner,
    uint32_t index, uint64_t generation) {
    if (!owner) return INVALID;
    lock_ledger(owner);
    struct member *actual = require_member(owner, index, generation);
    int rc = !actual || owner->retirement_failure || owner->native_active || owner->sdk_active || actual->callback_active ? HELD : 0;
    if (!rc && actual->factory_attempted && !actual->factory_returned) rc = HELD;
    if (!rc && actual->raw && (!actual->close_returned ||
        (!actual->statement && actual->close_code != SQLITE_OK))) rc = HELD;
    if (!rc && actual->raw && !actual->statement && actual->sentinel_established && !actual->destructor_returned) rc = HELD;
    if (!rc && !actual->statement) for (uint32_t i = owner->databases; i < owner->count; i++) {
        struct member *child = &owner->members[i];
        if (child->admitted && child->parent == index && child->parent_generation == generation &&
            !child->consumed) { rc = HELD; break; }
    }
    unlock_ledger(owner);
    if (!rc) rc = tapal_recovery_namespace_require_closed_member_v1(owner->namespace_owner, owner, index, generation);
    return rc;
}
int32_t tapal_recovery_members_consume_storage_v1(struct tapal_recovery_member_ledger_v1 *owner,
    uint32_t index, uint64_t generation) {
    int rc = tapal_recovery_members_require_destroyed_v1(owner, index, generation);
    if (rc) return rc;
    lock_ledger(owner);
    struct member *actual = require_member(owner, index, generation);
    if (!actual || owner->native_active || owner->sdk_active) rc = retirement_hold(owner, HELD);
    else { actual->consumed = 1; actual->raw = NULL; }
    unlock_ledger(owner); return rc;
}
int32_t tapal_recovery_members_close_ledger_v1(struct tapal_recovery_member_ledger_v1 *owner) {
    if (!owner) return INVALID;
    lock_ledger(owner);
    if (owner->close_attempted) { int prior = owner->close_result; unlock_ledger(owner); return prior; }
    owner->closing = 1; owner->close_attempted = 1;
    int rc = owner->retirement_failure || owner->native_active || owner->sdk_active ? HELD : 0;
    for (uint32_t i = 0; !rc && i < owner->count; i++)
        if (owner->members[i].admitted && !owner->members[i].consumed) rc = HELD;
    owner->close_result = rc;
    unlock_ledger(owner); return rc;
}
int32_t tapal_recovery_members_destroy_ledger_v1(struct tapal_recovery_member_ledger_v1 *owner) {
    if (!owner) return INVALID;
    lock_ledger(owner);
    int rc = !owner->close_attempted || owner->close_result || owner->native_active || owner->sdk_active ? HELD : 0;
    unlock_ledger(owner);
    if (!rc) rc = tapal_recovery_namespace_require_retired_v1(owner->namespace_owner, owner);
    if (!rc) rc = tapal_recovery_namespace_unbind_retired_ledger_v1(owner->namespace_owner, owner);
    if (rc) return rc;
    memset(owner, 0, (size_t)owner->explicit_bytes);
    free(owner); return 0;
}
