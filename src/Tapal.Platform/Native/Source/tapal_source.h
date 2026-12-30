#ifndef TAPAL_SOURCE_H
#define TAPAL_SOURCE_H

#include <stdint.h>

#if defined(__GNUC__) || defined(__clang__)
#define TAPAL_SOURCE_EXPORT __attribute__((visibility("default")))
#else
#define TAPAL_SOURCE_EXPORT
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Fixed-width application ABI; native stat/flag layouts never cross this boundary. */
enum tapal_source_reason_v1 {
    TAPAL_SOURCE_OK = 0,
    TAPAL_SOURCE_UNSUPPORTED_PATH = 1,
    TAPAL_SOURCE_NOT_REGULAR = 2,
    TAPAL_SOURCE_LINK = 3,
    TAPAL_SOURCE_UNAVAILABLE = 4,
    TAPAL_SOURCE_INTERRUPTED = 5
};

/* Return an owned descriptor (including zero), or -1 with native errno/reason. */
TAPAL_SOURCE_EXPORT int32_t tapal_source_open_root_v1(int32_t *error, int32_t *reason);
TAPAL_SOURCE_EXPORT int32_t tapal_source_open_at_v1(int32_t parent, const char *component,
    int32_t want_directory, int32_t allow_directory_links, int32_t *error, int32_t *reason);

/* Close exactly once, including descriptor zero. Return 0 or native errno.
 * Used only before managed SafeFileHandle ownership can be established.
 * The caller must never retry a failed close against a possibly reused fd. */
TAPAL_SOURCE_EXPORT int32_t tapal_source_close_v1(int32_t descriptor);

/* Borrowed original exclusively created lifecycle descriptor plus its exact
 * bounded absolute named edge. Read-only native observations; no descriptor
 * create/duplicate/close, payload access, lock, unlink or durable authority.
 * Caller retains its genuine parent/root assumptions and excludes cooperating
 * replacement. Matching observations do not defeat a hostile external writer. */
TAPAL_SOURCE_EXPORT int32_t tapal_lifecycle_lock_require_named_v1(int32_t descriptor, const char *exact_path);

/* Unselected owned-capture primitive, NOT a storage-root/ACL/mount authority.
 * Caller retains an already admitted directory and excludes competing writers.
 * IDs describe live objects only; they are not durable adoption/delete tokens. */
struct tapal_owned_capture_identity_v1 {
    uint64_t parent_device, parent_inode, device, inode, owner;
};
/* disposition: 0=no create attempted, 1=outcome uncertain, 2=created,
 * 3=collision. Post-create failure preserves the entry; no unlink is attempted.
 * Success transfers BOTH descriptors. A failed call transfers neither. */
TAPAL_SOURCE_EXPORT int32_t tapal_owned_capture_create_v1(int32_t admitted_parent,
    const char *leaf, int32_t *retained_parent, struct tapal_owned_capture_identity_v1 *identity,
    int32_t *disposition, int32_t *error);
/* All operations return 0 or errno. Writes are append-only and at most 64 KiB;
 * a failure can follow partial mutation. Callers must poison, settle and close,
 * never replay the bytes. No internal EINTR retry or pathname reopening. */
TAPAL_SOURCE_EXPORT int32_t tapal_owned_capture_verify_v1(int32_t file, int32_t parent,
    const char *leaf, const struct tapal_owned_capture_identity_v1 *identity, int64_t expected_length);
TAPAL_SOURCE_EXPORT int32_t tapal_owned_capture_write_v1(int32_t file, int32_t parent,
    const char *leaf, const struct tapal_owned_capture_identity_v1 *identity,
    int64_t expected_length, const uint8_t *bytes, int32_t count);
/* Exact bounded readback through the original owned descriptor. pread does not
 * change the sequential writer position. Identity/name-edge verification runs
 * before and after; bytes are only evidence for later cryptographic checking,
 * never a durable ownership token. A failed call transfers no trusted bytes. */
TAPAL_SOURCE_EXPORT int32_t tapal_owned_capture_read_v1(int32_t file, int32_t parent,
    const char *leaf, const struct tapal_owned_capture_identity_v1 *identity,
    int64_t expected_length, int64_t offset, uint8_t *bytes, int32_t count);
/* Checks the name edge, fsync(file), checks again, fsync(parent), checks again.
 * No F_FULLFSYNC/power-loss/remote-filesystem durability guarantee is implied. */
TAPAL_SOURCE_EXPORT int32_t tapal_owned_capture_flush_v1(int32_t file, int32_t parent,
    const char *leaf, const struct tapal_owned_capture_identity_v1 *identity, int64_t expected_length);
/* Attempt both closes exactly once; return the first error. Never retry close. */
TAPAL_SOURCE_EXPORT int32_t tapal_owned_capture_close_v1(int32_t file, int32_t parent);

/* Default-off macOS desktop APFS identity backend. The authority remains
 * existing-only; missing locations are observations, not registration. An
 * explicitly observed SF_FIRMLINK is unsupported; lack of that flag does not
 * prove a physical-parent chain or absence of prior firmlink traversal. No stat
 * or passwd native layout crosses this ABI. Other targets return ENOTSUP. */
struct tapal_storage_mac_identity_v1 {
    uint64_t device, inode, owner, mode, kind, length, volume0, volume1;
};
TAPAL_SOURCE_EXPORT int32_t tapal_storage_mac_user_v1(uint64_t *uid, uint8_t *home, int32_t capacity);
TAPAL_SOURCE_EXPORT int32_t tapal_storage_mac_observe_v1(int32_t descriptor, uint64_t uid,
    int32_t private_node, struct tapal_storage_mac_identity_v1 *identity,
    uint8_t *mount, int32_t capacity);
/* One no-follow lookup of one bounded child under a retained directory fd.
 * Return 0 and one state below, or errno with state reset to UNKNOWN. MISSING
 * means this lookup returned ENOENT at that instant; it is not a durable claim,
 * a name-equivalence proof, or permission to create. A present state conveys no
 * retained identity: callers must use the existing verified open-at operation.
 * No pathname fallback, traversal, creation or payload access occurs. */
enum tapal_storage_mac_child_state_v1 {
    TAPAL_STORAGE_MAC_CHILD_UNKNOWN = 0,
    TAPAL_STORAGE_MAC_CHILD_MISSING = 1,
    TAPAL_STORAGE_MAC_CHILD_REGULAR = 2,
    TAPAL_STORAGE_MAC_CHILD_DIRECTORY = 3,
    TAPAL_STORAGE_MAC_CHILD_SYMLINK = 4,
    TAPAL_STORAGE_MAC_CHILD_OTHER = 5
};
TAPAL_SOURCE_EXPORT int32_t tapal_storage_mac_probe_child_v1(int32_t parent,
    const char *component, int32_t *state);
/* A deliberately narrow negative name relation for two currently absent
 * direct children of one retained APFS directory. Only distinct names of
 * 1 through 255 lowercase ASCII bytes from 'a'-'z', '0'-'9', '.', '_' and '-'
 * are admitted, with at least one letter or digit and no trailing dot. All
 * other pairs return 0 with disjoint=0. The function rechecks both missing
 * edges and parent/volume observations. Success is a current-name relation,
 * not an owned create, durable reservation or future mount/alias guarantee. */
TAPAL_SOURCE_EXPORT int32_t tapal_storage_mac_absent_siblings_v1(int32_t parent,
    const char *first, const char *second, int32_t *disjoint);
/* One-way check for an already opened directory below the retained home
 * anchor. Reopen the child's fixed ".." edge and require the same live parent
 * object before/after. A successful result is not a general firmlink, alias,
 * missing-name or crash-durable relation proof. Other targets return ENOTSUP. */
TAPAL_SOURCE_EXPORT int32_t tapal_storage_mac_directory_parent_v1(int32_t parent,
    int32_t child);
/* Existing private regular file only; no creation/truncation/unlock-by-path. */
TAPAL_SOURCE_EXPORT int32_t tapal_storage_mac_lock_v1(int32_t descriptor, uint64_t uid);

/* Dormant, read-only, fixed /Users system-firmlink probe. The caller retains
 * root throughout this call. On success only, users_target is an owned open
 * descriptor; close it exactly once. The observation is not a home/config
 * capability, installation witness or authority to create/read credentials.
 * Other targets and unsupported layout return no descriptor. */
enum tapal_config_mac_bridge_outcome_v1 {
    TAPAL_CONFIG_MAC_BRIDGE_UNCONFIRMED = 0,
    TAPAL_CONFIG_MAC_BRIDGE_OBSERVED = 1,
    TAPAL_CONFIG_MAC_BRIDGE_UNSUPPORTED = 2
};
struct tapal_config_mac_users_bridge_identity_v1 {
    uint64_t root_device, root_inode, root_fsid0, root_fsid1;
    uint64_t users_device, users_inode, users_fsid0, users_fsid1;
};
TAPAL_SOURCE_EXPORT int32_t tapal_config_mac_open_users_bridge_v1(int32_t root,
    int32_t *users_target, struct tapal_config_mac_users_bridge_identity_v1 *identity,
    int32_t *outcome);

/* Selected existing managed-blob input; never create, write, unlink or migrate.
 * Acquired fd is written into the pre-owned receiver before post-open checks.
 * Even a returned error leaves that actual fd with the caller, who closes once.
 * Error/observations are data, never authority or a physical-retirement grant. */
struct tapal_blob_source_observation_v1 {
    uint64_t device, inode, kind, links, length, modified_seconds, modified_nanos,
        changed_seconds, changed_nanos, volume0, volume1;
};
TAPAL_SOURCE_EXPORT int32_t tapal_blob_source_open_v1(int32_t parent, const char *name,
    int32_t directory, int32_t root, int32_t *actual_descriptor,
    struct tapal_blob_source_observation_v1 *observation);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_source_verify_v1(int32_t parent, const char *name,
    int32_t descriptor, int32_t root,
    const struct tapal_blob_source_observation_v1 *expected);

/* Existing-only opaque managed-root enumeration. Reserve the actual receiver
 * before start; every failed start retains its duplicate/DIR/uncertainty. Names
 * are copied before another readdir, and open_current uses only private state.
 * state: 1=regular, 2=directory, 3=EOF; all errors hold complete census. Close
 * returns the cached sole native attempt; destroy is allowed only after success.
 * These objects/facts grant no profile, schema, alias or publication authority. */
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_reserve_v1(void **actual_cursor);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_start_v1(void *actual_cursor, int32_t directory);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_next_v1(void *actual_cursor, uint8_t *name,
    int32_t capacity, int32_t *length, int32_t *state);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_open_current_v1(void *actual_cursor,
    int32_t *actual_descriptor, struct tapal_blob_source_observation_v1 *observation);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_verify_v1(void *actual_cursor, int32_t directory);
/* Fresh pass only for the same original EOF cursor/directory, at most twice.
 * Every v1 entry/default remains unchanged; no copied name admits a factory. */
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_restart_v2(void *actual_cursor, int32_t directory);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_close_v1(void *actual_cursor);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_census_destroy_v1(void *actual_cursor);

/* Private selected long writer receiver. Data/Store remains the issuer of root,
 * input, publication and SQL authority; these outputs grant none of those. */
struct tapal_blob_stage_node_v2 { uint64_t device, inode, owner, mode, volume0, volume1; };
struct tapal_blob_stage_receiver_v2 {
    int32_t profile_parent, root, staging, category, publication_namespace, file;
    int32_t body_error, acl_error, acl_attempted, create_attempted, created,
        publish_attempted, published;
    uint32_t directory_attempts, directories_created, reserved;
    int64_t physical_length, last_completed;
    uint64_t acl_pointer;
    struct tapal_blob_stage_node_v2 profile_parent_node, root_node, staging_node,
        category_node, namespace_node, file_node;
};
/* Every acquired fd/ACL is stored before validation. Caller initialized fd=-1.
 * Errors preserve acquired outputs; body_error and acl_error are independent.
 * Only LP64 selected backends are supported; older ABI entry points unchanged. */
TAPAL_SOURCE_EXPORT int32_t tapal_blob_stage_open_root_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *profile_parent_path, const char *root_leaf);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_stage_create_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *stage_leaf, int32_t attachment, const char *namespace_leaf);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_stage_verify_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, int64_t expected_length);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_stage_write_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, const uint8_t *bytes,
    int32_t count, int64_t expected_length);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_stage_flush_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, int64_t expected_length);
TAPAL_SOURCE_EXPORT int32_t tapal_blob_stage_publish_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, int64_t expected_length);
/* Cache each actual close including failure; never retry or reinterpret fd zero. */
TAPAL_SOURCE_EXPORT int32_t tapal_blob_stage_close_descriptor_v2(int32_t *descriptor,
    int32_t *attempted, int32_t *result);

#ifdef __cplusplus
}
#endif
#endif
