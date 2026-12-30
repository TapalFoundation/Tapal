/* SPDX-License-Identifier: Apache-2.0
 * Copyright 2026 Tapal contributors.
 * Read-only exact Data copies, original WAL absence and isolated derived SHM.
 * No source files are reopened, no original SHM is trusted, no engine is loaded.
 */
#include "tapal_recovery_namespace.h"
#include "tapal_sqlite_vfs_abi.h"
#include <stdlib.h>
#include <string.h>
#include <stdatomic.h>
#include <limits.h>
#if defined(_MSC_VER)
#define THREAD_LOCAL __declspec(thread)
#else
#define THREAD_LOCAL _Thread_local
#endif

typedef sqlite3_vfs *(SQLITE_APICALL *find_fn)(const char *);
typedef int (SQLITE_APICALL *register_fn)(sqlite3_vfs *, int);
typedef int (SQLITE_APICALL *unregister_fn)(sqlite3_vfs *);
struct region { struct region *next; int index, size; uint64_t charged; unsigned char data[]; };
struct source_file {
    sqlite3_file base;
    struct tapal_recovery_namespace_v1 *owner;
    struct source_file *next;
    uint32_t member; uint64_t generation;
    int wal, closed, lock, mapped;
    unsigned int shared_locks, exclusive_locks;
};
struct tapal_recovery_namespace_v1 {
    atomic_flag gate;
    struct tapal_recovery_namespace_exports_v1 exports;
    struct tapal_recovery_namespace_source_v1 source;
    find_fn find; register_fn register_vfs; unregister_fn unregister_vfs;
    tapal_recovery_source_current_v1 require_current;
    tapal_recovery_source_charge_v1 charge;
    sqlite3_vfs vfs, *system_vfs;
    struct tapal_recovery_member_ledger_v1 *ledger;
    struct source_file *files;
    struct region *regions, *pending_region;
    char name[64], database[64], wal[68], shm[68];
    uint64_t explicit_bytes, native_generation;
    uint32_t native_member;
    int registered, registration_attempted, registration_returned;
    int callbacks, allocation_active, sdk_active, native_active, native_retirement;
    int retirement_attempted, retirement_result, retired, held;
};
static atomic_uint_least64_t next_name = ATOMIC_VAR_INIT(0);
static THREAD_LOCAL struct tapal_recovery_namespace_v1 *current_namespace;
static THREAD_LOCAL unsigned char thread_identity;
static THREAD_LOCAL void *entry_thread;
static void lock_ns(struct tapal_recovery_namespace_v1 *n) {
    while (atomic_flag_test_and_set_explicit(&n->gate, memory_order_acquire)) { }
}
static void unlock_ns(struct tapal_recovery_namespace_v1 *n) { atomic_flag_clear_explicit(&n->gate, memory_order_release); }
static int hold(struct tapal_recovery_namespace_v1 *n) { n->held = -1; return -1; }
static void wipe(void *p, size_t length) { volatile unsigned char *bytes = p; while (length--) *bytes++ = 0; }
static int same_name(const char *actual, const char *expected) { return actual && strcmp(actual, expected) == 0; }
static int actual_frame(struct tapal_recovery_namespace_v1 *n, int retirement) {
    return n && current_namespace == n && entry_thread == &thread_identity &&
        !n->retired && !n->retirement_attempted &&
        (n->sdk_active || n->native_active) &&
        (retirement || (!n->held && !n->native_retirement));
}
static int begin_callback(struct tapal_recovery_namespace_v1 *n, int retirement) {
    if (!actual_frame(n, retirement)) return SQLITE_IOERR;
    /* Never call a managed source/credit receiver while holding a native gate. */
    if (!retirement && n->require_current(n->source.context, (uint64_t)(uintptr_t)n)) return SQLITE_IOERR;
    lock_ns(n);
    int rc = actual_frame(n, retirement) ? SQLITE_OK : SQLITE_IOERR;
    if (!rc) ++n->callbacks;
    unlock_ns(n); return rc;
}
static void end_callback(struct tapal_recovery_namespace_v1 *n) {
    lock_ns(n); if (n->callbacks <= 0) hold(n); else --n->callbacks; unlock_ns(n);
}
static int file_begin(sqlite3_file *f, int retirement) {
    struct source_file *s = (struct source_file *)f;
    if (!s || !s->owner || s->closed) return SQLITE_IOERR;
    return begin_callback(s->owner, retirement);
}
static int source_close(sqlite3_file *f) {
    struct source_file *s = (struct source_file *)f;
    int rc = file_begin(f, 1); if (rc) return rc;
    struct tapal_recovery_namespace_v1 *n = s->owner;
    lock_ns(n);
    struct source_file **at = &n->files;
    while (*at && *at != s) at = &(*at)->next;
    if (*at != s) rc = SQLITE_IOERR_CLOSE;
    else {
        *at = s->next; s->closed = 1; s->mapped = 0;
        s->shared_locks = s->exclusive_locks = 0; s->base.pMethods = NULL;
    }
    if (rc) hold(n);
    unlock_ns(n); end_callback(n); return rc;
}
static int source_read(sqlite3_file *f, void *output, int amount, sqlite3_int64 offset) {
    struct source_file *s = (struct source_file *)f;
    if (amount < 0 || offset < 0 || (!output && amount)) return SQLITE_IOERR_READ;
    int rc = file_begin(f, 0); if (rc) return rc;
    struct tapal_recovery_namespace_v1 *n = s->owner;
    uint64_t length = s->wal ? n->source.wal_length : n->source.main_length;
    const unsigned char *bytes = (const unsigned char *)(uintptr_t)(s->wal ? n->source.wal_bytes : n->source.main_bytes);
    uint64_t start = (uint64_t)offset;
    size_t copied = start >= length ? 0 : (size_t)(length - start < (uint64_t)amount ? length - start : (uint64_t)amount);
    if (copied) memcpy(output, bytes + (size_t)start, copied);
    if (copied < (size_t)amount) { memset((unsigned char *)output + copied, 0, (size_t)amount - copied); rc = SQLITE_IOERR_SHORT_READ; }
    end_callback(n); return rc;
}
static int source_write(sqlite3_file *f, const void *bytes, int amount, sqlite3_int64 offset) {
    (void)bytes; (void)amount; (void)offset;
    int rc = file_begin(f, 0); if (rc) return rc;
    end_callback(((struct source_file *)f)->owner); return SQLITE_READONLY;
}
static int source_truncate(sqlite3_file *f, sqlite3_int64 length) {
    (void)length; int rc = file_begin(f, 0); if (rc) return rc;
    end_callback(((struct source_file *)f)->owner); return SQLITE_READONLY;
}
static int source_sync(sqlite3_file *f, int flags) {
    (void)flags; int rc = file_begin(f, 0); if (rc) return rc;
    end_callback(((struct source_file *)f)->owner); return SQLITE_OK;
}
static int source_size(sqlite3_file *f, sqlite3_int64 *size) {
    if (!size) return SQLITE_IOERR_FSTAT; *size = 0;
    int rc = file_begin(f, 0); if (rc) return rc;
    struct source_file *s = (struct source_file *)f;
    *size = (sqlite3_int64)(s->wal ? s->owner->source.wal_length : s->owner->source.main_length);
    end_callback(s->owner); return SQLITE_OK;
}
static int source_lock(sqlite3_file *f, int requested) {
    int rc = file_begin(f, 0); if (rc) return rc;
    struct source_file *s = (struct source_file *)f;
    if (requested != SQLITE_LOCK_SHARED && requested != SQLITE_LOCK_NONE) rc = SQLITE_READONLY;
    else s->lock = requested;
    end_callback(s->owner); return rc;
}
static int source_unlock(sqlite3_file *f, int requested) {
    int rc = file_begin(f, 1); if (rc) return rc;
    struct source_file *s = (struct source_file *)f;
    if (requested != SQLITE_LOCK_SHARED && requested != SQLITE_LOCK_NONE) rc = SQLITE_IOERR_UNLOCK;
    else s->lock = requested;
    end_callback(s->owner); return rc;
}
static int source_reserved(sqlite3_file *f, int *result) {
    if (!result) return SQLITE_IOERR_CHECKRESERVEDLOCK; *result = 0;
    int rc = file_begin(f, 0); if (rc) return rc;
    end_callback(((struct source_file *)f)->owner); return SQLITE_OK;
}
static int source_control(sqlite3_file *f, int op, void *argument) {
    (void)op; (void)argument; int rc = file_begin(f, 0); if (rc) return rc;
    end_callback(((struct source_file *)f)->owner); return SQLITE_NOTFOUND;
}
static int source_sector(sqlite3_file *f) { (void)f; return 512; }
static int source_characteristics(sqlite3_file *f) { (void)f; return 0; } /* Not SQLITE_IOCAP_IMMUTABLE: WAL remains meaningful. */
static int source_map(sqlite3_file *f, int index, int size, int extend, void volatile **output) {
    if (!output) return SQLITE_IOERR_SHMMAP; *output = NULL;
    struct source_file *s = (struct source_file *)f;
    /* SQLite's bExtend is nonzero truth, not a wire Boolean: the actual WAL
     * recovery path passes writeLock==2 while rebuilding the derived index. */
    if (index < 0 || size <= 0 || s->wal) return SQLITE_IOERR_SHMMAP;
    int rc = file_begin(f, 0); if (rc) return rc;
    struct tapal_recovery_namespace_v1 *n = s->owner;
    lock_ns(n);
    struct region *r = n->regions;
    while (r && r->index != index) r = r->next;
    if (r) {
        if (r->size != size) rc = SQLITE_IOERR_SHMMAP;
        else { *output = r->data; s->mapped = 1; }
        unlock_ns(n); end_callback(n); return rc;
    }
    if (!extend) { unlock_ns(n); end_callback(n); return SQLITE_OK; }
    if (n->allocation_active || (uint64_t)size > SIZE_MAX - sizeof(struct region)) rc = SQLITE_IOERR_SHMMAP;
    else n->allocation_active = 1;
    unlock_ns(n);
    if (!rc) {
        uint64_t bytes = (uint64_t)sizeof(struct region) + (uint64_t)size;
        /* Every global region high-water has a real Registry reservation before
         * its calloc, with actual requested size. No one-item/global guessed cap. */
        if (n->charge(n->source.context, (uint64_t)(uintptr_t)n, bytes)) rc = SQLITE_NOMEM;
        else {
            r = calloc(1, (size_t)bytes);
            lock_ns(n); n->pending_region = r; unlock_ns(n); /* Receiver before any subsequent work. */
            if (!r) rc = SQLITE_NOMEM;
            else { r->index = index; r->size = size; r->charged = bytes; }
        }
        lock_ns(n);
        if (!rc) { r->next = n->regions; n->regions = r; n->pending_region = NULL; *output = r->data; s->mapped = 1; }
        n->allocation_active = 0;
        unlock_ns(n);
    }
    end_callback(n); return rc;
}
static int source_shm_lock(sqlite3_file *f, int offset, int count, int flags) {
    struct source_file *s = (struct source_file *)f;
    int retirement = (flags & SQLITE_SHM_UNLOCK) != 0;
    int rc = file_begin(f, retirement); if (rc) return rc;
    if (offset < 0 || count <= 0 || offset > SQLITE_SHM_NLOCK - count ||
        (flags != (SQLITE_SHM_LOCK|SQLITE_SHM_SHARED) && flags != (SQLITE_SHM_LOCK|SQLITE_SHM_EXCLUSIVE) &&
         flags != (SQLITE_SHM_UNLOCK|SQLITE_SHM_SHARED) && flags != (SQLITE_SHM_UNLOCK|SQLITE_SHM_EXCLUSIVE))) rc = SQLITE_IOERR_SHMLOCK;
    else {
        unsigned int mask = ((1u << count) - 1u) << offset;
        unsigned int *locks = flags & SQLITE_SHM_EXCLUSIVE ? &s->exclusive_locks : &s->shared_locks;
        unsigned int opposite = flags & SQLITE_SHM_EXCLUSIVE ? s->shared_locks : s->exclusive_locks;
        if (flags & SQLITE_SHM_UNLOCK) *locks &= ~mask;
        else if (opposite & mask) rc = SQLITE_BUSY; // Unlock is required before changing shared/exclusive mode.
        else *locks |= mask;
    }
    end_callback(s->owner); return rc;
}
static void source_barrier(sqlite3_file *f) {
    if (!file_begin(f, 0)) { atomic_thread_fence(memory_order_seq_cst); end_callback(((struct source_file *)f)->owner); }
}
static int source_unmap(sqlite3_file *f, int delete_flag) {
    (void)delete_flag; int rc = file_begin(f, 1); if (rc) return rc;
    struct source_file *s = (struct source_file *)f; s->mapped = 0; s->shared_locks = s->exclusive_locks = 0;
    end_callback(s->owner); return SQLITE_OK;
}
static int source_fetch(sqlite3_file *f, sqlite3_int64 offset, int amount, void **output) {
    (void)offset; (void)amount; if (!output) return SQLITE_IOERR; *output = NULL;
    int rc = file_begin(f, 0); if (rc) return rc;
    end_callback(((struct source_file *)f)->owner); return SQLITE_OK; /* No unmanaged mmap pointer escapes. */
}
static int source_unfetch(sqlite3_file *f, sqlite3_int64 offset, void *output) {
    (void)offset; (void)output; int rc = file_begin(f, 1); if (rc) return rc;
    end_callback(((struct source_file *)f)->owner); return SQLITE_OK;
}
static const sqlite3_io_methods source_methods = {
    3, source_close, source_read, source_write, source_truncate, source_sync, source_size,
    source_lock, source_unlock, source_reserved, source_control, source_sector, source_characteristics,
    source_map, source_shm_lock, source_barrier, source_unmap, source_fetch, source_unfetch
};
static int vfs_open(sqlite3_vfs *vfs, const char *name, sqlite3_file *file, int flags, int *out_flags) {
    struct tapal_recovery_namespace_v1 *n = vfs->pAppData;
    file->pMethods = NULL;
    if (out_flags) *out_flags = 0;
    int rc = begin_callback(n, 0); if (rc) return rc;
    int wal = same_name(name, n->wal), main = same_name(name, n->database);
    if ((!main && !wal) || n->native_retirement ||
        (main && (!n->native_active || !(flags & SQLITE_OPEN_MAIN_DB))) || (wal && (!(flags & SQLITE_OPEN_WAL) || !n->source.wal_present)) ||
        (flags & (SQLITE_OPEN_DELETEONCLOSE|SQLITE_OPEN_MEMORY|SQLITE_OPEN_MAIN_JOURNAL|SQLITE_OPEN_TEMP_DB|SQLITE_OPEN_TEMP_JOURNAL|SQLITE_OPEN_TRANSIENT_DB|SQLITE_OPEN_SUBJOURNAL|SQLITE_OPEN_SUPER_JOURNAL))) rc = SQLITE_CANTOPEN;
    lock_ns(n);
    struct source_file *database = NULL;
    for (struct source_file *s = n->files; s; s = s->next) {
        if (s->wal == wal) rc = SQLITE_CANTOPEN; /* One actual historical DB/member; no aliases. */
        if (!s->wal) database = s;
    }
    if (wal && !database) rc = SQLITE_CANTOPEN;
    if (!rc) {
        struct source_file *s = (struct source_file *)file;
        memset(s, 0, sizeof(*s)); s->owner = n; s->wal = wal;
        // WAL can first open during a real prepare/step. Its parent is the
        // already registered exact main file, never the statement index or a DTO.
        s->member = wal ? database->member : n->native_member;
        s->generation = wal ? database->generation : n->native_generation;
        s->next = n->files; n->files = s; s->base.pMethods = &source_methods;
        if (out_flags) *out_flags = SQLITE_OPEN_READONLY | (wal ? SQLITE_OPEN_WAL : SQLITE_OPEN_MAIN_DB);
    }
    unlock_ns(n); end_callback(n); return rc;
}
static int vfs_delete(sqlite3_vfs *vfs, const char *name, int sync_dir) {
    (void)name; (void)sync_dir; struct tapal_recovery_namespace_v1 *n = vfs->pAppData;
    int rc = begin_callback(n, 0); if (rc) return rc; end_callback(n); return SQLITE_READONLY;
}
static int vfs_access(sqlite3_vfs *vfs, const char *name, int flags, int *result) {
    struct tapal_recovery_namespace_v1 *n = vfs->pAppData;
    if (!result) return SQLITE_IOERR_ACCESS; *result = 0;
    int rc = begin_callback(n, 0); if (rc) return rc;
    if (flags != SQLITE_ACCESS_READWRITE) *result = same_name(name,n->database) || (n->source.wal_present && same_name(name,n->wal));
    end_callback(n); return SQLITE_OK;
}
static int vfs_full_path(sqlite3_vfs *vfs, const char *name, int capacity, char *output) {
    struct tapal_recovery_namespace_v1 *n = vfs->pAppData;
    int rc = begin_callback(n, 0); if (rc) return rc;
    size_t length = strlen(n->database) + 1;
    if (!same_name(name,n->database) || capacity <= 0 || (size_t)capacity < length || !output) rc = SQLITE_CANTOPEN;
    else memcpy(output,n->database,length);
    end_callback(n); return rc;
}
static void *vfs_dl_open(sqlite3_vfs *vfs, const char *name) { (void)vfs; (void)name; return NULL; }
static void vfs_dl_error(sqlite3_vfs *vfs, int capacity, char *output) {
    (void)vfs; if (capacity > 0 && output) { const char *s = "Recovery extensions are unavailable."; size_t length = strlen(s); if (length >= (size_t)capacity) length = (size_t)capacity-1; memcpy(output,s,length); output[length]=0; }
}
static void (*vfs_dl_sym(sqlite3_vfs *vfs, void *handle, const char *name))(void) { (void)vfs; (void)handle; (void)name; return NULL; }
static void vfs_dl_close(sqlite3_vfs *vfs, void *handle) { (void)vfs; (void)handle; }
static int vfs_random(sqlite3_vfs *vfs, int amount, char *output) {
    struct tapal_recovery_namespace_v1 *n=vfs->pAppData; if (begin_callback(n,0)) return 0;
    int result=n->system_vfs->xRandomness(n->system_vfs,amount,output); end_callback(n); return result;
}
static int vfs_sleep(sqlite3_vfs *vfs, int micros) {
    struct tapal_recovery_namespace_v1 *n=vfs->pAppData; if (begin_callback(n,0)) return 0;
    int result=n->system_vfs->xSleep(n->system_vfs,micros); end_callback(n); return result;
}
static int vfs_time(sqlite3_vfs *vfs, double *value) {
    struct tapal_recovery_namespace_v1 *n=vfs->pAppData; int rc=begin_callback(n,0); if(rc)return rc;
    rc=n->system_vfs->xCurrentTime(n->system_vfs,value); end_callback(n); return rc;
}
static int vfs_error(sqlite3_vfs *vfs, int capacity, char *output) { vfs_dl_error(vfs,capacity,output); return 0; }
static int vfs_time64(sqlite3_vfs *vfs, sqlite3_int64 *value) {
    struct tapal_recovery_namespace_v1 *n=vfs->pAppData; int rc=begin_callback(n,0); if(rc)return rc;
    if(n->system_vfs->iVersion<2 || !n->system_vfs->xCurrentTimeInt64) rc=SQLITE_NOTFOUND;
    else rc=n->system_vfs->xCurrentTimeInt64(n->system_vfs,value); end_callback(n); return rc;
}
static int vfs_set_system(sqlite3_vfs *vfs, const char *name, sqlite3_syscall_ptr call) { (void)vfs;(void)name;(void)call;return SQLITE_NOTFOUND; }
static sqlite3_syscall_ptr vfs_get_system(sqlite3_vfs *vfs,const char *name) { (void)vfs;(void)name;return NULL; }
static const char *vfs_next_system(sqlite3_vfs *vfs,const char *name) { (void)vfs;(void)name;return NULL; }
static int unique_name(char *name, char *database) {
    uint_least64_t previous=atomic_load_explicit(&next_name,memory_order_relaxed);
    for (;;) {
        if(previous==UINT64_MAX) return -1;
        if(atomic_compare_exchange_weak_explicit(&next_name,&previous,previous+1,memory_order_relaxed,memory_order_relaxed)) break;
    }
    const char *prefix="tapal-recovery-"; size_t at=strlen(prefix); memcpy(name,prefix,at);
    for(int shift=60;shift>=0;shift-=4) name[at++]= "0123456789abcdef"[((previous+1)>>shift)&15]; name[at]=0;
    memcpy(database,name,at); memcpy(database+at,"-database",10); return 0;
}
static uint64_t namespace_owned_peak(void) {
    /* The actual read-only namespace retains at most main+WAL. One additional
     * serial SQLite xOpen candidate is zero/unattached on refusal. Prehold the
     * App-declared szOsFile portion before SQLite's allocator, separately from
     * supported SQLite/SQLCipher private heap. This is not a global heap cap. */
    return (uint64_t)sizeof(struct tapal_recovery_namespace_v1) + 3u * (uint64_t)sizeof(struct source_file);
}
int32_t tapal_recovery_namespace_measure_v1(uint64_t *bytes) { if(!bytes)return -2; *bytes=namespace_owned_peak();return 0; }
int32_t tapal_recovery_namespace_reserve_v1(const struct tapal_recovery_namespace_exports_v1 *exports,
    const struct tapal_recovery_namespace_source_v1 *source,uint64_t charged,struct tapal_recovery_namespace_v1 **output) {
    if(!output)return -2; *output=NULL;
    if(!exports || !source || charged!=namespace_owned_peak() ||
        !source->context || !source->require_current || !source->charge || !source->main_bytes || !source->main_length || source->reserved ||
        source->main_length>SIZE_MAX || source->main_length>INT64_MAX || source->wal_length>SIZE_MAX || source->wal_length>INT64_MAX ||
        (source->wal_present!=0 && source->wal_present!=1) || (!source->wal_present && (source->wal_bytes || source->wal_length)) ||
        (source->wal_present && !source->wal_bytes))return -2;
    const uint64_t *addresses=exports->members.addresses;
    for(uint32_t i=0;i<TAPAL_RECOVERY_EXPORT_COUNT;i++) if(!addresses[i] || addresses[i]>UINTPTR_MAX)return -2;
    if(!exports->vfs_find || !exports->vfs_register || !exports->vfs_unregister || exports->vfs_find>UINTPTR_MAX ||
        exports->vfs_register>UINTPTR_MAX || exports->vfs_unregister>UINTPTR_MAX || source->context>UINTPTR_MAX ||
        source->require_current>UINTPTR_MAX || source->charge>UINTPTR_MAX || source->main_bytes>UINTPTR_MAX || source->wal_bytes>UINTPTR_MAX)return -2;
    struct tapal_recovery_namespace_v1 *n=calloc(1,sizeof(*n)); *output=n; if(!n)return -3;
    n->gate=(atomic_flag)ATOMIC_FLAG_INIT; n->exports=*exports;n->source=*source;n->explicit_bytes=sizeof(*n);
    n->find=(find_fn)(uintptr_t)exports->vfs_find;n->register_vfs=(register_fn)(uintptr_t)exports->vfs_register;n->unregister_vfs=(unregister_fn)(uintptr_t)exports->vfs_unregister;
    n->require_current=(tapal_recovery_source_current_v1)(uintptr_t)source->require_current;n->charge=(tapal_recovery_source_charge_v1)(uintptr_t)source->charge;
    if(unique_name(n->name,n->database))return hold(n);
    memcpy(n->wal,n->database,strlen(n->database)+1);strcat(n->wal,"-wal");
    memcpy(n->shm,n->database,strlen(n->database)+1);strcat(n->shm,"-shm");
    n->system_vfs=n->find(NULL);
    if(!n->system_vfs || !n->system_vfs->xRandomness || !n->system_vfs->xSleep || !n->system_vfs->xCurrentTime || n->find(n->name))return hold(n);
    n->vfs=(sqlite3_vfs){3,sizeof(struct source_file),64,NULL,n->name,n,vfs_open,vfs_delete,vfs_access,vfs_full_path,
        vfs_dl_open,vfs_dl_error,vfs_dl_sym,vfs_dl_close,vfs_random,vfs_sleep,vfs_time,vfs_error,vfs_time64,vfs_set_system,vfs_get_system,vfs_next_system};
    n->registration_attempted=1;
    int rc=n->register_vfs(&n->vfs,0);n->registration_returned=1;
    if(rc!=SQLITE_OK || n->find(n->name)!=&n->vfs)return hold(n);
    n->registered=1; return 0;
}
int32_t tapal_recovery_namespace_names_v1(struct tapal_recovery_namespace_v1 *n,uint8_t *database,uint32_t db_capacity,uint8_t *vfs,uint32_t vfs_capacity) {
    if(tapal_recovery_namespace_require_current_v1(n) || !database || !vfs || db_capacity<strlen(n->database)+1 || vfs_capacity<strlen(n->name)+1)return -1;
    memcpy(database,n->database,strlen(n->database)+1);memcpy(vfs,n->name,strlen(n->name)+1);return 0;
}
int32_t tapal_recovery_namespace_require_current_v1(struct tapal_recovery_namespace_v1 *n) {
    if(!n || !n->registered || n->retirement_attempted || n->retired || n->held)return -1;
    return n->require_current(n->source.context,(uint64_t)(uintptr_t)n) || n->find(n->name)!=&n->vfs ? -1 : 0;
}
int32_t tapal_recovery_namespace_bind_member_ledger_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger,const struct tapal_recovery_exports_v1 *exports) {
    if(!ledger || !exports || tapal_recovery_namespace_require_current_v1(n) || memcmp(exports,&n->exports.members,sizeof(*exports)))return -1;
    lock_ns(n); int rc=n->ledger?-1:0;if(!rc)n->ledger=ledger;unlock_ns(n);return rc;
}
int32_t tapal_recovery_namespace_require_member_open_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger,uint32_t member,uint64_t generation,const uint8_t *name,const uint8_t *vfs,int32_t flags) {
    (void)member;
    if(!n || !ledger || !generation || n->ledger!=ledger || flags!=(SQLITE_OPEN_READONLY|SQLITE_OPEN_PRIVATECACHE) ||
        !same_name((const char *)name,n->database) || !same_name((const char *)vfs,n->name) || tapal_recovery_namespace_require_current_v1(n))return -1;
    return 0;
}
int32_t tapal_recovery_namespace_enter_sdk_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger) {
    if(tapal_recovery_namespace_require_current_v1(n) || n->ledger!=ledger || current_namespace)return -1;
    lock_ns(n);int rc=n->sdk_active || n->native_active?-1:0;
    if(!rc){n->sdk_active=1;current_namespace=n;entry_thread=&thread_identity;}unlock_ns(n);return rc;
}
int32_t tapal_recovery_namespace_leave_sdk_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger) {
    if(!n || !ledger)return -1;
    lock_ns(n);int rc=n->ledger!=ledger || !actual_frame(n,1) || !n->sdk_active || n->native_active || n->callbacks?-1:0;
    if(!rc){n->sdk_active=0;current_namespace=NULL;entry_thread=NULL;}else hold(n);unlock_ns(n);return rc;
}
int32_t tapal_recovery_namespace_enter_native_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger,uint32_t member,uint64_t generation,int32_t retirement) {
    if(!n || n->ledger!=ledger || !generation || (retirement!=0 && retirement!=1))return -1;
    if(!retirement && tapal_recovery_namespace_require_current_v1(n))return -1;
    lock_ns(n);int rc=n->native_active || n->retired || n->retirement_attempted || (retirement?n->sdk_active:!actual_frame(n,0))?-1:0;
    if(!rc && retirement && current_namespace) rc=-1;
    if(!rc){n->native_active=1;n->native_retirement=retirement;n->native_member=member;n->native_generation=generation;
        if(retirement){current_namespace=n;entry_thread=&thread_identity;}}
    unlock_ns(n);return rc;
}
int32_t tapal_recovery_namespace_leave_native_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger) {
    if(!n || !ledger)return -1;
    lock_ns(n);int rc=n->ledger!=ledger || !actual_frame(n,1) || !n->native_active || n->callbacks?-1:0;
    if(!rc){if(n->native_retirement){current_namespace=NULL;entry_thread=NULL;}n->native_active=0;n->native_retirement=0;n->native_member=0;n->native_generation=0;}else hold(n);
    unlock_ns(n);return rc;
}
int32_t tapal_recovery_namespace_require_closed_member_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger,uint32_t member,uint64_t generation) {
    if(!n || n->ledger!=ledger)return -1;lock_ns(n);int rc=n->callbacks || n->native_active || n->sdk_active?-1:0;
    for(struct source_file *f=n->files;!rc && f;f=f->next)if(f->member==member && f->generation==generation)rc=-1;
    unlock_ns(n);return rc;
}
int32_t tapal_recovery_namespace_retire_v1(struct tapal_recovery_namespace_v1 *n) {
    if(!n)return -1;lock_ns(n);
    if(n->retirement_attempted){int old=n->retirement_result;unlock_ns(n);return old;}
    n->retirement_attempted=1;n->retirement_result=-1;
    int rc=n->callbacks || n->sdk_active || n->native_active || n->allocation_active || n->files || n->pending_region ||
        (n->registration_attempted && !n->registration_returned)?-1:0;
    unlock_ns(n);if(rc)return rc;
    if(n->registered || (n->registration_returned && n->find(n->name)==&n->vfs)) {
        if(n->find(n->name)!=&n->vfs || n->unregister_vfs(&n->vfs)!=SQLITE_OK || n->find(n->name))return -1;
        n->registered=0;
    }
    struct region *r=n->regions;
    while(r){struct region *next=r->next;wipe(r,(size_t)r->charged);free(r);r=next;}n->regions=NULL;
    n->retired=1;n->retirement_result=0;return 0;
}
int32_t tapal_recovery_namespace_require_retired_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger) {
    return !n || n->ledger!=ledger || !n->retired || n->retirement_result || n->registered || n->callbacks || n->files || n->regions || n->pending_region?-1:0;
}
int32_t tapal_recovery_namespace_unbind_retired_ledger_v1(struct tapal_recovery_namespace_v1 *n,struct tapal_recovery_member_ledger_v1 *ledger) {
    if(tapal_recovery_namespace_require_retired_v1(n,ledger))return -1;n->ledger=NULL;return 0;
}
int32_t tapal_recovery_namespace_destroy_v1(struct tapal_recovery_namespace_v1 *n) {
    if(!n || !n->retired || n->retirement_result || n->ledger || n->registered || n->files || n->regions || n->pending_region || n->callbacks || n->sdk_active || n->native_active)return -1;
    uint64_t bytes=n->explicit_bytes;wipe(n,(size_t)bytes);free(n);return 0;
}
