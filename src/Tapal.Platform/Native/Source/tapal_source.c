#if defined(__linux__) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE 1
#endif
#ifndef _POSIX_C_SOURCE
#define _POSIX_C_SOURCE 200809L
#endif
#if defined(__APPLE__) && !defined(_DARWIN_C_SOURCE)
#define _DARWIN_C_SOURCE 1
#endif
#if defined(_FILE_OFFSET_BITS) && _FILE_OFFSET_BITS != 64
#error Tapal source admission requires 64-bit file offsets
#endif
#ifndef _FILE_OFFSET_BITS
#define _FILE_OFFSET_BITS 64
#endif

#include "tapal_source.h"
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

_Static_assert(sizeof(int) == sizeof(int32_t), "Tapal source ABI requires a 32-bit descriptor");
_Static_assert(sizeof(((struct stat *)0)->st_size) >= sizeof(int64_t),
    "Tapal source admission requires a 64-bit native file size");

/* No emulated flag fallback: a target without these SDK contracts must fail its
 * native build rather than silently weakening source admission. */
#if !defined(O_DIRECTORY) || !defined(O_NOFOLLOW) || !defined(O_CLOEXEC) || !defined(AT_SYMLINK_NOFOLLOW)
#error Required descriptor-relative no-follow source flags are unavailable
#endif

static int32_t fail(int native_error, int32_t failure_reason, int32_t *error, int32_t *reason)
{
    if (error != NULL) *error = native_error;
    if (reason != NULL) *reason = native_error == EINTR ? TAPAL_SOURCE_INTERRUPTED : failure_reason;
    return -1;
}

static int32_t fail_open(int native_error, int32_t *error, int32_t *reason)
{
    int32_t failure_reason = TAPAL_SOURCE_UNAVAILABLE;
    if (native_error == ELOOP) failure_reason = TAPAL_SOURCE_LINK;
    else if (native_error == ENAMETOOLONG || native_error == EINVAL)
        failure_reason = TAPAL_SOURCE_UNSUPPORTED_PATH;
    return fail(native_error, failure_reason, error, reason);
}

static int32_t fail_owned(int descriptor, int native_error, int32_t failure_reason,
    int32_t *error, int32_t *reason)
{
    /* Preserve the operation's error. Never retry close after EINTR. */
    (void)close(descriptor);
    return fail(native_error, failure_reason, error, reason);
}

int32_t tapal_source_open_root_v1(int32_t *error, int32_t *reason)
{
    if (error == NULL || reason == NULL) return fail(EINVAL, TAPAL_SOURCE_UNSUPPORTED_PATH, error, reason);
    *error = 0; *reason = TAPAL_SOURCE_OK;
    int descriptor = open("/", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (descriptor < 0) return fail_open(errno, error, reason);
    struct stat status;
    if (fstat(descriptor, &status) != 0)
        return fail_owned(descriptor, errno, TAPAL_SOURCE_UNAVAILABLE, error, reason);
    if (!S_ISDIR(status.st_mode))
        return fail_owned(descriptor, ENOTDIR, TAPAL_SOURCE_NOT_REGULAR, error, reason);
    return descriptor;
}

int32_t tapal_source_open_at_v1(int32_t parent, const char *component, int32_t want_directory,
    int32_t allow_directory_links, int32_t *error, int32_t *reason)
{
    if (error == NULL || reason == NULL || component == NULL || component[0] == '\0' ||
        strchr(component, '/') != NULL || strcmp(component, ".") == 0 || strcmp(component, "..") == 0 ||
        (want_directory != 0 && want_directory != 1) ||
        (allow_directory_links != 0 && allow_directory_links != 1))
        return fail(EINVAL, TAPAL_SOURCE_UNSUPPORTED_PATH, error, reason);
    *error = 0; *reason = TAPAL_SOURCE_OK;
    if (parent < 0) return fail(EBADF, TAPAL_SOURCE_UNAVAILABLE, error, reason);

    /* Following a parent link is an explicit compatibility policy, not a
     * containment or alias-authorization proof. The final leaf never follows. */
    int follow_directory_link = want_directory && allow_directory_links;
    struct stat before;
    if (fstatat(parent, component, &before, follow_directory_link ? 0 : AT_SYMLINK_NOFOLLOW) != 0)
        return fail_open(errno, error, reason);
    if (S_ISLNK(before.st_mode)) return fail(ELOOP, TAPAL_SOURCE_LINK, error, reason);
    if (want_directory ? !S_ISDIR(before.st_mode) : !S_ISREG(before.st_mode))
        return fail(want_directory ? ENOTDIR : EINVAL, TAPAL_SOURCE_NOT_REGULAR, error, reason);

    int flags = O_RDONLY | O_CLOEXEC | O_NONBLOCK | O_NOCTTY;
    if (!follow_directory_link) flags |= O_NOFOLLOW;
    if (want_directory) flags |= O_DIRECTORY;
    int descriptor = openat(parent, component, flags);
    if (descriptor < 0) return fail_open(errno, error, reason);

    struct stat after;
    if (fstat(descriptor, &after) != 0)
        return fail_owned(descriptor, errno, TAPAL_SOURCE_UNAVAILABLE, error, reason);
    if (want_directory ? !S_ISDIR(after.st_mode) : !S_ISREG(after.st_mode))
        return fail_owned(descriptor, want_directory ? ENOTDIR : EINVAL, TAPAL_SOURCE_NOT_REGULAR, error, reason);
    if (before.st_dev != after.st_dev || before.st_ino != after.st_ino)
        return fail_owned(descriptor, ESTALE, TAPAL_SOURCE_UNAVAILABLE, error, reason);

    /* O_NONBLOCK prevents FIFO rendezvous even if a leaf changed after fstatat.
     * It is not a deadline for arbitrary device drivers or filesystem calls.
     * Only verified regular files/directories are returned. Leave the flag set;
     * it has no nonblocking payload semantics for ordinary regular files. */
    return descriptor;
}

int32_t tapal_source_close_v1(int32_t descriptor)
{
    if (descriptor < 0) return EBADF;
    return close(descriptor) == 0 ? 0 : errno;
}

int32_t tapal_lifecycle_lock_require_named_v1(int32_t descriptor, const char *exact_path)
{
    if (descriptor < 0 || exact_path == NULL || exact_path[0] != '/' ||
        strnlen(exact_path, 4097) > 4096) return EINVAL;
    struct stat before, edge, after;
    if (fstat(descriptor, &before) != 0) return errno;
    if (!S_ISREG(before.st_mode) || before.st_nlink != 1 || (before.st_mode & 07777) != 0600 ||
        before.st_uid != geteuid() || before.st_size != 0) return ESTALE;
    if (lstat(exact_path, &edge) != 0) return errno;
    if (!S_ISREG(edge.st_mode) || edge.st_nlink != 1 || (edge.st_mode & 07777) != 0600 ||
        edge.st_uid != before.st_uid || edge.st_size != 0 || edge.st_dev != before.st_dev || edge.st_ino != before.st_ino)
        return ESTALE;
    if (fstat(descriptor, &after) != 0) return errno;
    if (!S_ISREG(after.st_mode) || after.st_nlink != 1 || (after.st_mode & 07777) != 0600 ||
        after.st_uid != before.st_uid || after.st_size != 0 || after.st_dev != before.st_dev || after.st_ino != before.st_ino)
        return ESTALE;
    return 0; /* A live borrowed observation only; never a delete/adoption token. */
}

/* Separate ABI: existing source admission remains read-only and unchanged. */
#if !defined(F_DUPFD_CLOEXEC)
#error Retained owned capture requires atomic close-on-exec descriptor duplication
#endif
_Static_assert(sizeof(struct tapal_owned_capture_identity_v1) == 40, "Owned capture ABI size changed");
_Static_assert(sizeof(((struct stat *)0)->st_dev) <= sizeof(uint64_t), "Device ID exceeds owned capture ABI");
_Static_assert(sizeof(((struct stat *)0)->st_ino) <= sizeof(uint64_t), "Inode ID exceeds owned capture ABI");
_Static_assert(sizeof(((struct stat *)0)->st_uid) <= sizeof(uint64_t), "Owner ID exceeds owned capture ABI");

static int owned_leaf_valid(const char *leaf)
{
    if (leaf == NULL || leaf[0] == '\0') return 0;
    size_t length = strnlen(leaf, 256);
    return length <= 255 && strchr(leaf, '/') == NULL &&
        strcmp(leaf, ".") != 0 && strcmp(leaf, "..") != 0;
}

static int owned_regular_matches(const struct stat *value,
    const struct tapal_owned_capture_identity_v1 *identity, int64_t length)
{
    return S_ISREG(value->st_mode) && value->st_nlink == 1 &&
        (value->st_mode & 07777) == 0600 && (uint64_t)value->st_uid == identity->owner &&
        identity->owner == (uint64_t)geteuid() && (uint64_t)value->st_dev == identity->device &&
        (uint64_t)value->st_ino == identity->inode && value->st_size >= 0 &&
        (uint64_t)value->st_size == (uint64_t)length;
}

int32_t tapal_owned_capture_verify_v1(int32_t file, int32_t parent, const char *leaf,
    const struct tapal_owned_capture_identity_v1 *identity, int64_t expected_length)
{
    if (file < 0 || parent < 0 || file == parent || identity == NULL ||
        expected_length < 0 || expected_length > 536870912 || !owned_leaf_valid(leaf)) return EINVAL;
    struct stat directory, handle, edge, after;
    if (fstat(parent, &directory) != 0) return errno;
    if (!S_ISDIR(directory.st_mode) || (uint64_t)directory.st_dev != identity->parent_device ||
        (uint64_t)directory.st_ino != identity->parent_inode) return ESTALE;
    if (fstat(file, &handle) != 0) return errno;
    if (!owned_regular_matches(&handle, identity, expected_length)) return ESTALE;
    if (fstatat(parent, leaf, &edge, AT_SYMLINK_NOFOLLOW) != 0) return errno;
    if (!owned_regular_matches(&edge, identity, expected_length)) return ESTALE;
    if (fstat(file, &after) != 0) return errno;
    if (!owned_regular_matches(&after, identity, expected_length)) return ESTALE;
    /* Only our sequential writer owns this descriptor. Do not silently seek. */
    off_t position = lseek(file, 0, SEEK_CUR);
    if (position == (off_t)-1) return errno;
    return (uint64_t)position == (uint64_t)expected_length ? 0 : ESTALE;
}

int32_t tapal_owned_capture_close_v1(int32_t file, int32_t parent)
{
    int first_error = 0;
    if (file >= 0 && close(file) != 0) first_error = errno;
    if (parent >= 0 && parent != file && close(parent) != 0 && first_error == 0) first_error = errno;
    return first_error;
}

int32_t tapal_owned_capture_create_v1(int32_t admitted_parent, const char *leaf,
    int32_t *retained_parent, struct tapal_owned_capture_identity_v1 *identity,
    int32_t *disposition, int32_t *error)
{
    if (retained_parent == NULL || identity == NULL || disposition == NULL || error == NULL) return -1;
    *retained_parent = -1; *disposition = 0; *error = 0;
    memset(identity, 0, sizeof(*identity));
    if (admitted_parent < 0 || !owned_leaf_valid(leaf)) { *error = EINVAL; return -1; }
    int parent = fcntl(admitted_parent, F_DUPFD_CLOEXEC, 0);
    if (parent < 0) { *error = errno; return -1; }
    struct stat directory;
    if (fstat(parent, &directory) != 0) { *error = errno; (void)close(parent); return -1; }
    if (!S_ISDIR(directory.st_mode)) { *error = ENOTDIR; (void)close(parent); return -1; }
    identity->parent_device = (uint64_t)directory.st_dev;
    identity->parent_inode = (uint64_t)directory.st_ino;
    *disposition = 1; /* Once creation is invoked, an unclassified failure is uncertain. */
    /* Keep the original owned descriptor readable for authenticated readback.
     * A pathname reopen could observe a different object after capture. */
    int file = openat(parent, leaf, O_RDWR | O_CREAT | O_EXCL | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY, 0600);
    if (file < 0)
    {
        *error = errno;
        if (*error == EEXIST) *disposition = 3;
        (void)close(parent);
        return -1;
    }
    *disposition = 2;
    struct stat created;
    if (fstat(file, &created) != 0) *error = errno;
    else
    {
        identity->device = (uint64_t)created.st_dev;
        identity->inode = (uint64_t)created.st_ino;
        identity->owner = (uint64_t)created.st_uid;
        *error = tapal_owned_capture_verify_v1(file, parent, leaf, identity, 0);
    }
    if (*error != 0)
    {
        (void)tapal_owned_capture_close_v1(file, parent);
        return -1; /* Preserve created entry; never delete by a possibly replaced name. */
    }
    *retained_parent = parent;
    return file;
}

int32_t tapal_owned_capture_write_v1(int32_t file, int32_t parent, const char *leaf,
    const struct tapal_owned_capture_identity_v1 *identity, int64_t expected_length,
    const uint8_t *bytes, int32_t count)
{
    if (count < 0 || count > 65536 || (count != 0 && bytes == NULL) ||
        expected_length < 0 || expected_length > 536870912 - count) return EINVAL;
    int error = tapal_owned_capture_verify_v1(file, parent, leaf, identity, expected_length);
    if (error != 0) return error;
    int32_t completed = 0;
    while (completed < count)
    {
        ssize_t written = write(file, bytes + completed, (size_t)(count - completed));
        if (written < 0) return errno; /* No automatic replay even on EINTR. */
        if (written == 0) return EIO;
        completed += (int32_t)written;
    }
    return tapal_owned_capture_verify_v1(file, parent, leaf, identity, expected_length + count);
}

int32_t tapal_owned_capture_read_v1(int32_t file, int32_t parent, const char *leaf,
    const struct tapal_owned_capture_identity_v1 *identity, int64_t expected_length,
    int64_t offset, uint8_t *bytes, int32_t count)
{
    if (count < 0 || count > 65536 || (count != 0 && bytes == NULL) ||
        expected_length < 0 || expected_length > 536870912 ||
        offset < 0 || offset > expected_length || count > expected_length - offset) return EINVAL;
    int error = tapal_owned_capture_verify_v1(file, parent, leaf, identity, expected_length);
    if (error != 0) return error;
    int32_t completed = 0;
    while (completed < count)
    {
        /* pread leaves the sequential writer's expected file position intact. */
        ssize_t read_count = pread(file, bytes + completed, (size_t)(count - completed),
            (off_t)(offset + completed));
        if (read_count < 0) return errno;
        if (read_count == 0) return EIO;
        completed += (int32_t)read_count;
    }
    return tapal_owned_capture_verify_v1(file, parent, leaf, identity, expected_length);
}

int32_t tapal_owned_capture_flush_v1(int32_t file, int32_t parent, const char *leaf,
    const struct tapal_owned_capture_identity_v1 *identity, int64_t expected_length)
{
    int error = tapal_owned_capture_verify_v1(file, parent, leaf, identity, expected_length);
    if (error != 0) return error;
    if (fsync(file) != 0) return errno;
    error = tapal_owned_capture_verify_v1(file, parent, leaf, identity, expected_length);
    if (error != 0) return error;
    if (fsync(parent) != 0) return errno;
    return tapal_owned_capture_verify_v1(file, parent, leaf, identity, expected_length);
}

/* Read-only, existing authority/location inspection. Never selected implicitly. */
#if defined(__APPLE__)
#include <TargetConditionals.h>
#if TARGET_OS_OSX
#include <pwd.h>
#include <sys/attr.h>
#include <sys/vnode.h>
#include <sys/acl.h>
#include <sys/file.h>
#include <sys/mount.h>
#endif
#endif
_Static_assert(sizeof(struct tapal_storage_mac_identity_v1) == 64, "Storage identity ABI size changed");

int32_t tapal_storage_mac_user_v1(uint64_t *uid, uint8_t *home, int32_t capacity)
{
#if defined(__APPLE__) && TARGET_OS_OSX
    if (uid == NULL || home == NULL || capacity != 1024) return EINVAL;
    memset(home, 0, (size_t)capacity); *uid = 0;
    uid_t current = geteuid();
    if (current == 0 || getuid() != current) return EPERM;
    char buffer[65536];
    struct passwd user, *result = NULL;
    int error = getpwuid_r(current, &user, buffer, sizeof(buffer), &result);
    if (error != 0) return error;
    if (result == NULL || result->pw_uid != current || result->pw_dir == NULL) return EINVAL;
    size_t length = strnlen(result->pw_dir, (size_t)capacity);
    if (length < 2 || length >= (size_t)capacity || result->pw_dir[0] != '/') return EINVAL;
    memcpy(home, result->pw_dir, length);
    if (geteuid() != current || getuid() != current) return EPERM;
    *uid = (uint64_t)current;
    return 0;
#else
    (void)uid; (void)home; (void)capacity;
    return ENOTSUP;
#endif
}

int32_t tapal_storage_mac_observe_v1(int32_t descriptor, uint64_t uid,
    int32_t private_node, struct tapal_storage_mac_identity_v1 *identity,
    uint8_t *mount, int32_t capacity)
{
#if defined(__APPLE__) && TARGET_OS_OSX
    if (descriptor < 0 || identity == NULL || mount == NULL || capacity != 1024 ||
        (private_node != 0 && private_node != 1)) return EINVAL;
    memset(identity, 0, sizeof(*identity)); memset(mount, 0, (size_t)capacity);
    if (uid == 0 || uid != (uint64_t)geteuid() || uid != (uint64_t)getuid()) return EPERM;
    struct stat status;
    if (fstat(descriptor, &status) != 0) return errno;
    /* An explicitly marked firmlink is a traversal point, not an ordinary
     * physical directory edge. Absence of this flag is not proof that an
     * earlier component did not traverse one. */
    if ((status.st_flags & SF_FIRMLINK) != 0) return ENOTSUP;
    if (!S_ISDIR(status.st_mode) && !S_ISREG(status.st_mode)) return EINVAL;
    if (S_ISREG(status.st_mode) && (status.st_nlink != 1 || status.st_size < 0)) return EINVAL;
    if ((uint64_t)status.st_uid != uid && status.st_uid != 0) return EPERM;
    if ((status.st_mode & 0022) != 0 || (status.st_mode & 07000) != 0) return EPERM;
    if (private_node && ((uint64_t)status.st_uid != uid ||
        (status.st_mode & 0777) != (S_ISDIR(status.st_mode) ? 0700 : 0600))) return EPERM;
    /* Conservative policy: reject every extended ACE, including deny-only ACLs.
     * No interpretation of inheritance or principal membership is guessed. */
    acl_t acl = acl_get_fd_np(descriptor, ACL_TYPE_EXTENDED);
    if (acl == NULL) return errno;
    int acl_error = 0;
    if (acl_valid(acl) != 0) acl_error = errno;
    else
    {
        acl_entry_t entry;
        errno = 0;
        int found = acl_get_entry(acl, ACL_FIRST_ENTRY, &entry);
        if (found == 0) acl_error = EPERM;
        else if (found != -1 || errno != EINVAL) acl_error = errno != 0 ? errno : EIO;
        /* Apple acl_get_entry returns -1/EINVAL for the end of a valid empty ACL. */
    }
    if (acl_free(acl) != 0 && acl_error == 0) acl_error = errno;
    if (acl_error != 0) return acl_error;
    struct statfs filesystem;
    if (fstatfs(descriptor, &filesystem) != 0) return errno;
    if (strncmp(filesystem.f_fstypename, "apfs", sizeof(filesystem.f_fstypename)) != 0 ||
        !(filesystem.f_flags & MNT_LOCAL) ||
        (filesystem.f_flags & (MNT_UNION | MNT_UNKNOWNPERMISSIONS | MNT_AUTOMOUNTED)) != 0) return ENOTSUP;
    size_t length = strnlen(filesystem.f_mntonname, sizeof(filesystem.f_mntonname));
    if (length == 0 || length >= sizeof(filesystem.f_mntonname) || length >= (size_t)capacity) return ENOTSUP;
    memcpy(mount, filesystem.f_mntonname, length);
    identity->device = (uint64_t)status.st_dev; identity->inode = (uint64_t)status.st_ino;
    identity->owner = (uint64_t)status.st_uid; identity->mode = (uint64_t)(status.st_mode & 07777);
    identity->kind = S_ISDIR(status.st_mode) ? 2 : 1;
    identity->length = S_ISREG(status.st_mode) ? (uint64_t)status.st_size : 0;
    identity->volume0 = (uint64_t)(uint32_t)filesystem.f_fsid.val[0];
    identity->volume1 = (uint64_t)(uint32_t)filesystem.f_fsid.val[1];
    return 0;
#else
    (void)descriptor; (void)uid; (void)private_node; (void)identity; (void)mount; (void)capacity;
    return ENOTSUP;
#endif
}

int32_t tapal_storage_mac_probe_child_v1(int32_t parent, const char *component, int32_t *state)
{
#if defined(__APPLE__) && TARGET_OS_OSX
    if (state == NULL) return EINVAL;
    *state = TAPAL_STORAGE_MAC_CHILD_UNKNOWN;
    if (parent < 0 || component == NULL) return EINVAL;
    size_t length = strnlen(component, 256);
    if (length == 0 || length > 255 || strchr(component, '/') != NULL ||
        strcmp(component, ".") == 0 || strcmp(component, "..") == 0) return EINVAL;
    struct stat directory;
    if (fstat(parent, &directory) != 0) return errno;
    if (!S_ISDIR(directory.st_mode)) return ENOTDIR;
    struct stat child;
    if (fstatat(parent, component, &child, AT_SYMLINK_NOFOLLOW) != 0)
    {
        int error = errno;
        if (error != ENOENT) return error;
        *state = TAPAL_STORAGE_MAC_CHILD_MISSING;
        return 0;
    }
    /* Report an observed firmlink as unsupported; a target without this flag
     * still needs separate physical-parent evidence for negative relations. */
    if ((child.st_flags & SF_FIRMLINK) != 0)
    {
        *state = TAPAL_STORAGE_MAC_CHILD_OTHER;
        return 0;
    }
    *state = S_ISREG(child.st_mode) ? TAPAL_STORAGE_MAC_CHILD_REGULAR :
        S_ISDIR(child.st_mode) ? TAPAL_STORAGE_MAC_CHILD_DIRECTORY :
        S_ISLNK(child.st_mode) ? TAPAL_STORAGE_MAC_CHILD_SYMLINK :
        TAPAL_STORAGE_MAC_CHILD_OTHER;
    return 0;
#else
    (void)parent; (void)component;
    if (state != NULL) *state = TAPAL_STORAGE_MAC_CHILD_UNKNOWN;
    return ENOTSUP;
#endif
}

#if defined(__APPLE__) && TARGET_OS_OSX
static int tapal_storage_mac_simple_name(const char *name)
{
    if (name == NULL) return 0;
    size_t length = strnlen(name, 256);
    if (length == 0 || length > 255 || name[length - 1] == '.') return 0;
    int has_letter_or_digit = 0;
    for (size_t index = 0; index < length; ++index)
    {
        unsigned char character = (unsigned char)name[index];
        if ((character >= 'a' && character <= 'z') ||
            (character >= '0' && character <= '9')) has_letter_or_digit = 1;
        else if (character != '.' && character != '_' && character != '-') return 0;
    }
    return has_letter_or_digit;
}

static int tapal_storage_mac_absent_at(int parent, const char *name)
{
    struct stat child;
    if (fstatat(parent, name, &child, AT_SYMLINK_NOFOLLOW) == 0) return ESTALE;
    return errno == ENOENT ? 0 : errno;
}

static int tapal_storage_mac_supported_parent(int parent, struct stat *status,
    struct statfs *filesystem)
{
    if (fstat(parent, status) != 0) return errno;
    if (!S_ISDIR(status->st_mode) || (status->st_flags & SF_FIRMLINK) != 0) return ENOTSUP;
    if (fstatfs(parent, filesystem) != 0) return errno;
    if (strncmp(filesystem->f_fstypename, "apfs", sizeof(filesystem->f_fstypename)) != 0 ||
        !(filesystem->f_flags & MNT_LOCAL) ||
        (filesystem->f_flags & (MNT_UNION | MNT_UNKNOWNPERMISSIONS | MNT_AUTOMOUNTED)) != 0)
        return ENOTSUP;
    return 0;
}
#endif

int32_t tapal_storage_mac_absent_siblings_v1(int32_t parent, const char *first,
    const char *second, int32_t *disjoint)
{
#if defined(__APPLE__) && TARGET_OS_OSX
    if (disjoint == NULL) return EINVAL;
    *disjoint = 0;
    if (parent < 0 || first == NULL || second == NULL) return EINVAL;
    /* All admitted bytes are invariant under Unicode normalization. Because
     * lowercase ASCII has no further case fold, unequal admitted names stay
     * unequal on both APFS case variants. The result is deliberately narrower
     * than a general filesystem name-comparison algorithm. */
    if (!tapal_storage_mac_simple_name(first) ||
        !tapal_storage_mac_simple_name(second) || strcmp(first, second) == 0) return 0;
    struct stat before, after;
    struct statfs before_fs, after_fs;
    int error = tapal_storage_mac_supported_parent(parent, &before, &before_fs);
    if (error != 0) return error;
    if ((error = tapal_storage_mac_absent_at(parent, first)) != 0) return error;
    if ((error = tapal_storage_mac_absent_at(parent, second)) != 0) return error;
    if ((error = tapal_storage_mac_absent_at(parent, second)) != 0) return error;
    if ((error = tapal_storage_mac_absent_at(parent, first)) != 0) return error;
    if ((error = tapal_storage_mac_supported_parent(parent, &after, &after_fs)) != 0) return error;
    size_t before_mount_length = strnlen(before_fs.f_mntonname, sizeof(before_fs.f_mntonname));
    size_t after_mount_length = strnlen(after_fs.f_mntonname, sizeof(after_fs.f_mntonname));
    if (before_mount_length == 0 || before_mount_length >= sizeof(before_fs.f_mntonname) ||
        after_mount_length != before_mount_length) return ESTALE;
    if (before.st_dev != after.st_dev || before.st_ino != after.st_ino ||
        before.st_uid != after.st_uid || before.st_mode != after.st_mode ||
        before_fs.f_fsid.val[0] != after_fs.f_fsid.val[0] ||
        before_fs.f_fsid.val[1] != after_fs.f_fsid.val[1] ||
        before_fs.f_flags != after_fs.f_flags ||
        memcmp(before_fs.f_mntonname, after_fs.f_mntonname,
            before_mount_length) != 0) return ESTALE;
    *disjoint = 1;
    return 0;
#else
    (void)parent; (void)first; (void)second;
    if (disjoint != NULL) *disjoint = 0;
    return ENOTSUP;
#endif
}

int32_t tapal_storage_mac_directory_parent_v1(int32_t parent, int32_t child)
{
#if defined(__APPLE__) && TARGET_OS_OSX
    if (parent < 0 || child < 0 || parent == child) return EINVAL;
    struct stat before_parent, before_child, observed_parent, after_parent, after_child;
    if (fstat(parent, &before_parent) != 0) return errno;
    if (fstat(child, &before_child) != 0) return errno;
    if (!S_ISDIR(before_parent.st_mode) || !S_ISDIR(before_child.st_mode) ||
        (before_parent.st_dev == before_child.st_dev &&
            before_parent.st_ino == before_child.st_ino)) return EINVAL;
    /* The fixed internal ".." is resolved relative to the retained child fd,
     * not a caller path. Do not follow a link or accept a different parent. */
    int upward = openat(child, "..", O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (upward < 0) return errno;
    int error = 0;
    if (fstat(upward, &observed_parent) != 0) error = errno;
    else if (!S_ISDIR(observed_parent.st_mode) ||
        observed_parent.st_dev != before_parent.st_dev ||
        observed_parent.st_ino != before_parent.st_ino) error = ESTALE;
    if (error == 0 && fstat(parent, &after_parent) != 0) error = errno;
    if (error == 0 && fstat(child, &after_child) != 0) error = errno;
    if (error == 0 && (after_parent.st_dev != before_parent.st_dev ||
        after_parent.st_ino != before_parent.st_ino ||
        after_child.st_dev != before_child.st_dev ||
        after_child.st_ino != before_child.st_ino)) error = ESTALE;
    if (close(upward) != 0 && error == 0) error = errno;
    return error;
#else
    (void)parent; (void)child;
    return ENOTSUP;
#endif
}

int32_t tapal_storage_mac_lock_v1(int32_t descriptor, uint64_t uid)
{
#if defined(__APPLE__) && TARGET_OS_OSX
    struct tapal_storage_mac_identity_v1 identity;
    uint8_t mount[1024];
    int error = tapal_storage_mac_observe_v1(descriptor, uid, 1, &identity, mount, sizeof(mount));
    if (error != 0) return error;
    if (identity.kind != 1) return EINVAL;
    return flock(descriptor, LOCK_EX | LOCK_NB) == 0 ? 0 : errno;
#else
    (void)descriptor; (void)uid;
    return ENOTSUP;
#endif
}

_Static_assert(sizeof(struct tapal_config_mac_users_bridge_identity_v1) == 64, "Bridge ABI size changed");

/* Dormant read-only probe of the fixed system /Users firmlink. This ABI does
 * not admit the user's home or any Tapal private directory. */
#if defined(__APPLE__) && TARGET_OS_OSX
static int tapal_config_mac_same_object(const struct stat *left, const struct stat *right)
{
    return left->st_dev == right->st_dev && left->st_ino == right->st_ino &&
        S_ISDIR(left->st_mode) && S_ISDIR(right->st_mode);
}

static int tapal_config_mac_supported_apfs(int fd, struct stat *entry,
    struct statfs *volume, int system_root)
{
    if (fstat(fd, entry) != 0 || fstatfs(fd, volume) != 0) return ESTALE;
    if (!S_ISDIR(entry->st_mode) || entry->st_uid != 0 ||
        (entry->st_mode & (0022 | 07000)) != 0 ||
        (entry->st_flags & SF_FIRMLINK) != 0 ||
        strncmp(volume->f_fstypename, "apfs", sizeof(volume->f_fstypename)) != 0 ||
        (volume->f_flags & MNT_LOCAL) == 0 ||
        (volume->f_flags & (MNT_UNION | MNT_UNKNOWNPERMISSIONS | MNT_AUTOMOUNTED)) != 0)
        return ENOTSUP;
    size_t mount_length = strnlen(volume->f_mntonname,
        sizeof(volume->f_mntonname));
    if (mount_length == 0 || mount_length >= sizeof(volume->f_mntonname))
        return ENOTSUP;
    if (system_root && ((volume->f_flags & MNT_RDONLY) == 0 ||
        strcmp(volume->f_mntonname, "/") != 0)) return ENOTSUP;
    if (!system_root && (volume->f_flags & MNT_RDONLY) != 0) return ENOTSUP;
    return 0;
}

static int tapal_config_mac_same_observation(const struct stat *first,
    const struct statfs *first_volume, const struct stat *second,
    const struct statfs *second_volume)
{
    return tapal_config_mac_same_object(first, second) &&
        first->st_uid == second->st_uid && first->st_mode == second->st_mode &&
        first->st_flags == second->st_flags &&
        first_volume->f_fsid.val[0] == second_volume->f_fsid.val[0] &&
        first_volume->f_fsid.val[1] == second_volume->f_fsid.val[1] &&
        first_volume->f_flags == second_volume->f_flags &&
        strcmp(first_volume->f_mntonname, second_volume->f_mntonname) == 0;
}

/* A fresh open-at of the fixed '.' gives an independent directory cursor.
 * fcntl(F_DUPFD_CLOEXEC) would share the caller's enumeration offset. */
static int tapal_config_mac_users_source(int root)
{
    int directory = openat(root, ".", O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (directory < 0) return ESTALE;
    int error = 0, found = 0, completed = 0, seen = 0;
    struct stat first, independent;
    if (fstat(root, &first) != 0 || fstat(directory, &independent) != 0 ||
        !tapal_config_mac_same_object(&first, &independent)) error = ESTALE;
    struct attrlist request = {0};
    request.bitmapcount = ATTR_BIT_MAP_COUNT;
    request.commonattr = ATTR_CMN_RETURNED_ATTRS | ATTR_CMN_NAME |
        ATTR_CMN_ERROR | ATTR_CMN_OBJTYPE | ATTR_CMN_FLAGS;
    _Alignas(8) uint8_t buffer[16384];
    while (error == 0 && !completed && seen <= 256)
    {
        int count = getattrlistbulk(directory, &request, buffer, sizeof(buffer), 0);
        if (count < 0) { error = ESTALE; break; }
        if (count == 0) { completed = 1; break; }
        if (count > 256 - seen) { error = ENOTSUP; break; }
        seen += count;
        size_t used = 0;
        for (int index = 0; index < count; ++index)
        {
            uint32_t length;
            if (used > sizeof(buffer) - sizeof(length)) { error = ESTALE; break; }
            memcpy(&length, buffer + used, sizeof(length));
            if (length < sizeof(length) + sizeof(attribute_set_t) +
                    sizeof(attrreference_t) + sizeof(fsobj_type_t) + sizeof(uint32_t) ||
                length > sizeof(buffer) - used) { error = ESTALE; break; }
            const uint8_t *record = buffer + used;
            size_t cursor = sizeof(length);
            attribute_set_t returned;
            memcpy(&returned, record + cursor, sizeof(returned));
            cursor += sizeof(returned);
            const uint32_t required = ATTR_CMN_RETURNED_ATTRS |
                ATTR_CMN_NAME | ATTR_CMN_OBJTYPE | ATTR_CMN_FLAGS;
            if ((returned.commonattr & required) != required ||
                (returned.commonattr & ~request.commonattr) != 0 ||
                returned.volattr != 0 || returned.dirattr != 0 ||
                returned.fileattr != 0 || returned.forkattr != 0)
                { error = ESTALE; break; }
            if ((returned.commonattr & ATTR_CMN_ERROR) != 0)
            {
                uint32_t entry_error;
                if (cursor > length - sizeof(entry_error))
                    { error = ESTALE; break; }
                memcpy(&entry_error, record + cursor, sizeof(entry_error));
                cursor += sizeof(entry_error);
                if (entry_error != 0) { error = ESTALE; break; }
            }
            if (cursor > length - sizeof(attrreference_t) -
                    sizeof(fsobj_type_t) - sizeof(uint32_t))
                { error = ESTALE; break; }
            size_t reference_at = cursor;
            attrreference_t name_reference;
            memcpy(&name_reference, record + cursor, sizeof(name_reference));
            cursor += sizeof(name_reference);
            fsobj_type_t kind;
            memcpy(&kind, record + cursor, sizeof(kind));
            cursor += sizeof(kind);
            uint32_t flags;
            memcpy(&flags, record + cursor, sizeof(flags));
            cursor += sizeof(flags);
            if (name_reference.attr_dataoffset < 0 ||
                (size_t)name_reference.attr_dataoffset > length - reference_at ||
                name_reference.attr_length == 0 || name_reference.attr_length > 768)
                { error = ESTALE; break; }
            size_t name_at = reference_at + (size_t)name_reference.attr_dataoffset;
            if (name_at < cursor || name_reference.attr_length > length - name_at)
                { error = ESTALE; break; }
            const uint8_t *name = record + name_at;
            if (name[name_reference.attr_length - 1] != 0 ||
                memchr(name, 0, name_reference.attr_length - 1) != NULL)
                { error = ESTALE; break; }
            if (name_reference.attr_length == 6 && memcmp(name, "Users", 6) == 0)
            {
                if (found != 0) { error = ESTALE; break; }
                if (kind != VDIR || (flags & SF_FIRMLINK) == 0)
                    { error = ENOTSUP; break; }
                found = 1;
            }
            used += length;
        }
    }
    if (error == 0 && (!completed || found != 1)) error = ENOTSUP;
    if (close(directory) != 0) error = ESTALE;
    return error;
}

static int tapal_config_mac_check_reverse(int root, int users,
    const struct stat *root_identity, const struct stat *users_identity)
{
    int parent = openat(users, "..", O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (parent < 0) return ESTALE;
    int error = 0;
    struct stat observed, root_after, users_after;
    if (fstat(parent, &observed) != 0 || fstat(root, &root_after) != 0 ||
        fstat(users, &users_after) != 0 ||
        !tapal_config_mac_same_object(&observed, root_identity) ||
        !tapal_config_mac_same_object(&root_after, root_identity) ||
        !tapal_config_mac_same_object(&users_after, users_identity)) error = ESTALE;
    if (close(parent) != 0) error = ESTALE;
    return error;
}
#endif

int32_t tapal_config_mac_open_users_bridge_v1(int32_t root, int32_t *retained_users,
    struct tapal_config_mac_users_bridge_identity_v1 *identity, int32_t *outcome)
{
    if (retained_users == NULL || identity == NULL || outcome == NULL) return EINVAL;
    *retained_users = -1;
    *outcome = TAPAL_CONFIG_MAC_BRIDGE_UNCONFIRMED;
    memset(identity, 0, sizeof(*identity));
#if defined(__APPLE__) && TARGET_OS_OSX
    if (root < 0 || geteuid() == 0 || getuid() != geteuid())
    {
        *outcome = TAPAL_CONFIG_MAC_BRIDGE_UNSUPPORTED;
        return ENOTSUP;
    }
    int error = 0, fixed_root = -1, users = -1, reopened = -1;
    struct stat root_status, users_status, check_status;
    struct statfs root_volume, users_volume, check_volume;
    if ((error = tapal_config_mac_supported_apfs(root, &root_status,
            &root_volume, 1)) != 0) goto done;
    fixed_root = open("/", O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (fixed_root < 0) { error = ESTALE; goto done; }
    if ((error = tapal_config_mac_supported_apfs(fixed_root, &check_status,
            &check_volume, 1)) != 0) goto done;
    if (!tapal_config_mac_same_object(&root_status, &check_status) ||
        root_volume.f_fsid.val[0] != check_volume.f_fsid.val[0] ||
        root_volume.f_fsid.val[1] != check_volume.f_fsid.val[1])
        { error = ESTALE; goto done; }
    if ((error = tapal_config_mac_users_source(root)) != 0) goto done;
    users = openat(root, "Users", O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (users < 0) { error = ESTALE; goto done; }
    if ((error = tapal_config_mac_supported_apfs(users, &users_status,
            &users_volume, 0)) != 0) goto done;
    if (users_status.st_dev == root_status.st_dev ||
        (users_volume.f_fsid.val[0] == root_volume.f_fsid.val[0] &&
         users_volume.f_fsid.val[1] == root_volume.f_fsid.val[1]) ||
        strcmp(users_volume.f_mntonname, root_volume.f_mntonname) == 0)
        { error = ENOTSUP; goto done; }
    if ((error = tapal_config_mac_check_reverse(root, users,
            &root_status, &users_status)) != 0) goto done;
    reopened = openat(root, "Users", O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (reopened < 0 ||
        (error = tapal_config_mac_supported_apfs(reopened, &check_status,
            &check_volume, 0)) != 0 ||
        !tapal_config_mac_same_object(&check_status, &users_status) ||
        check_volume.f_fsid.val[0] != users_volume.f_fsid.val[0] ||
        check_volume.f_fsid.val[1] != users_volume.f_fsid.val[1])
        { error = ESTALE; goto done; }
    if ((error = tapal_config_mac_users_source(root)) != 0) goto done;
    if ((error = tapal_config_mac_check_reverse(root, users,
            &root_status, &users_status)) != 0) goto done;
    struct stat final_root, final_users;
    struct statfs final_root_volume, final_users_volume;
    if ((error = tapal_config_mac_supported_apfs(root, &final_root,
            &final_root_volume, 1)) != 0 ||
        (error = tapal_config_mac_supported_apfs(users, &final_users,
            &final_users_volume, 0)) != 0 ||
        !tapal_config_mac_same_observation(&root_status, &root_volume,
            &final_root, &final_root_volume) ||
        !tapal_config_mac_same_observation(&users_status, &users_volume,
            &final_users, &final_users_volume))
        { error = ESTALE; goto done; }
    identity->root_device = (uint64_t)root_status.st_dev;
    identity->root_inode = (uint64_t)root_status.st_ino;
    identity->root_fsid0 = (uint64_t)(uint32_t)root_volume.f_fsid.val[0];
    identity->root_fsid1 = (uint64_t)(uint32_t)root_volume.f_fsid.val[1];
    identity->users_device = (uint64_t)users_status.st_dev;
    identity->users_inode = (uint64_t)users_status.st_ino;
    identity->users_fsid0 = (uint64_t)(uint32_t)users_volume.f_fsid.val[0];
    identity->users_fsid1 = (uint64_t)(uint32_t)users_volume.f_fsid.val[1];
done:
    if (reopened >= 0 && close(reopened) != 0) error = ESTALE;
    if (fixed_root >= 0 && close(fixed_root) != 0) error = ESTALE;
    if (error == 0)
    {
        *retained_users = users;
        *outcome = TAPAL_CONFIG_MAC_BRIDGE_OBSERVED;
        return 0;
    }
    if (users >= 0 && close(users) != 0) error = ESTALE; /* one close, never retry */
    memset(identity, 0, sizeof(*identity));
    if (error == ENOTSUP) *outcome = TAPAL_CONFIG_MAC_BRIDGE_UNSUPPORTED;
    return error;
#else
    (void)root;
    *outcome = TAPAL_CONFIG_MAC_BRIDGE_UNSUPPORTED;
    return ENOTSUP;
#endif
}

/* Selected managed-blob input only. All older entry points stay unchanged.
 * These calls never close an acquired descriptor. The caller supplies the
 * pre-owned receiver before entry and owns it even on a later observation A.
 * Existing configured root lookup may traverse OS ancestor aliases; descendants
 * are resolved only below that actual retained root and never follow links.
 * No catalog/root authority, immutable snapshot or deadline is issued here. */
#if defined(__APPLE__)
#include <sys/mount.h>
#elif defined(__linux__)
#include <sys/vfs.h>
#include <linux/magic.h>
#endif
_Static_assert(sizeof(struct tapal_blob_source_observation_v1) == 88,
    "Managed blob observation ABI size changed");

static int tapal_blob_volume(int fd, uint64_t *first, uint64_t *second)
{
#if defined(__APPLE__)
    struct statfs fs;
    if (fstatfs(fd, &fs) != 0) return errno;
    if (strncmp(fs.f_fstypename, "apfs", sizeof(fs.f_fstypename)) != 0 ||
        !(fs.f_flags & MNT_LOCAL) ||
        (fs.f_flags & (MNT_UNION | MNT_UNKNOWNPERMISSIONS | MNT_AUTOMOUNTED)) != 0)
        return ENOTSUP;
    *first = (uint64_t)(uint32_t)fs.f_fsid.val[0];
    *second = (uint64_t)(uint32_t)fs.f_fsid.val[1];
    return 0;
#elif defined(__linux__)
    struct statfs fs;
    if (fstatfs(fd, &fs) != 0) return errno;
    /* Finite local source policy, not a portable mount/namespace claim. */
    if (fs.f_type != EXT4_SUPER_MAGIC && fs.f_type != BTRFS_SUPER_MAGIC &&
        fs.f_type != XFS_SUPER_MAGIC && fs.f_type != TMPFS_MAGIC &&
        fs.f_type != F2FS_SUPER_MAGIC) return ENOTSUP;
    *first = (uint64_t)(uint32_t)fs.f_fsid.__val[0];
    *second = (uint64_t)(uint32_t)fs.f_fsid.__val[1];
    return 0;
#else
    (void)fd; (void)first; (void)second; return ENOTSUP;
#endif
}

static int tapal_blob_observe(int fd, int directory,
    struct tapal_blob_source_observation_v1 *out)
{
    struct stat s;
    if (fstat(fd, &s) != 0) return errno;
    if (directory ? !S_ISDIR(s.st_mode) : !S_ISREG(s.st_mode)) return EINVAL;
    if (!directory && (s.st_nlink != 1 || s.st_size < 0)) return EINVAL;
#if defined(__APPLE__) && defined(SF_FIRMLINK)
    if ((s.st_flags & SF_FIRMLINK) != 0) return ENOTSUP;
#endif
    out->device = (uint64_t)s.st_dev; out->inode = (uint64_t)s.st_ino;
    out->kind = directory ? 2 : 1; out->links = (uint64_t)s.st_nlink;
    out->length = directory ? 0 : (uint64_t)s.st_size;
#if defined(__APPLE__)
    out->modified_seconds = (uint64_t)s.st_mtimespec.tv_sec;
    out->modified_nanos = (uint64_t)s.st_mtimespec.tv_nsec;
    out->changed_seconds = (uint64_t)s.st_ctimespec.tv_sec;
    out->changed_nanos = (uint64_t)s.st_ctimespec.tv_nsec;
#elif defined(__linux__)
    out->modified_seconds = (uint64_t)s.st_mtim.tv_sec;
    out->modified_nanos = (uint64_t)s.st_mtim.tv_nsec;
    out->changed_seconds = (uint64_t)s.st_ctim.tv_sec;
    out->changed_nanos = (uint64_t)s.st_ctim.tv_nsec;
#else
    return ENOTSUP;
#endif
    return tapal_blob_volume(fd, &out->volume0, &out->volume1);
}

int32_t tapal_blob_source_open_v1(int32_t parent, const char *name,
    int32_t directory, int32_t root, int32_t *actual_descriptor,
    struct tapal_blob_source_observation_v1 *observation)
{
    if (actual_descriptor == NULL || *actual_descriptor != -1 || observation == NULL ||
        name == NULL || name[0] == '\0' || (directory != 0 && directory != 1) ||
        (root != 0 && root != 1) || (root && (!directory || name[0] != '/')) ||
        (!root && (parent < 0 || strchr(name, '/') != NULL ||
            strcmp(name, ".") == 0 || strcmp(name, "..") == 0))) return EINVAL;
    struct stat before;
    if ((root ? lstat(name, &before) :
        fstatat(parent, name, &before, AT_SYMLINK_NOFOLLOW)) != 0) return errno;
    if (S_ISLNK(before.st_mode)) return ELOOP;
    if (directory ? !S_ISDIR(before.st_mode) : !S_ISREG(before.st_mode)) return EINVAL;
    int flags = O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK | O_NOCTTY;
    if (directory) flags |= O_DIRECTORY;
    int fd = root ? open(name, flags) : openat(parent, name, flags);
    if (fd < 0) return errno;
    *actual_descriptor = fd; /* Actual custody before every post-open failure. */
    int error = tapal_blob_observe(fd, directory, observation);
    if (error != 0) return error;
    if ((uint64_t)before.st_dev != observation->device ||
        (uint64_t)before.st_ino != observation->inode) return ESTALE;
    return 0;
}

int32_t tapal_blob_source_verify_v1(int32_t parent, const char *name,
    int32_t descriptor, int32_t root,
    const struct tapal_blob_source_observation_v1 *expected)
{
    if (name == NULL || expected == NULL || descriptor < 0 ||
        (root != 0 && root != 1) || (!root && parent < 0) ||
        (expected->kind != 1 && expected->kind != 2)) return EINVAL;
    struct stat edge;
    if ((root ? lstat(name, &edge) :
        fstatat(parent, name, &edge, AT_SYMLINK_NOFOLLOW)) != 0) return errno;
    if (S_ISLNK(edge.st_mode) || (uint64_t)edge.st_dev != expected->device ||
        (uint64_t)edge.st_ino != expected->inode) return ESTALE;
    struct tapal_blob_source_observation_v1 current;
    int error = tapal_blob_observe(descriptor, expected->kind == 2, &current);
    if (error != 0) return error;
    if (current.device != expected->device || current.inode != expected->inode ||
        current.kind != expected->kind || current.volume0 != expected->volume0 ||
        current.volume1 != expected->volume1) return ESTALE;
    if (expected->kind == 1 && (current.links != expected->links ||
        current.length != expected->length || current.modified_seconds != expected->modified_seconds ||
        current.modified_nanos != expected->modified_nanos ||
        current.changed_seconds != expected->changed_seconds ||
        current.changed_nanos != expected->changed_nanos)) return ESTALE;
    return 0;
}

/* Existing-only managed-root census. All earlier entry bodies are unchanged.
 * The caller owns this exact cursor before any fd/DIR factory. A borrowed
 * dirent never crosses the ABI; the last copied name remains in this cursor.
 * No native cleanup is hidden in an acquisition error. */
#include <dirent.h>
#include <stdlib.h>
struct tapal_blob_census_cursor_v1 {
    DIR *directory;
    int duplicate, started, eof, current, current_directory;
    int close_started, close_error, factory_uncertain;
    int restarts;
    char name[256];
    struct tapal_blob_source_observation_v1 initial;
};
_Static_assert(sizeof(struct tapal_blob_census_cursor_v1) <= 512,
    "Census cursor exceeds the application fixed native credit");

int32_t tapal_blob_census_reserve_v1(void **actual_cursor)
{
    if (actual_cursor == NULL || *actual_cursor != NULL) return EINVAL;
    struct tapal_blob_census_cursor_v1 *cursor = calloc(1, sizeof(*cursor));
    if (cursor == NULL) return ENOMEM;
    *actual_cursor = cursor; /* Actual receiver precedes all subsequent work. */
    cursor->duplicate = -1;
    return 0;
}

int32_t tapal_blob_census_start_v1(void *actual_cursor, int32_t directory)
{
    struct tapal_blob_census_cursor_v1 *cursor = actual_cursor;
    if (cursor == NULL || directory < 0 || cursor->started || cursor->close_started) return EINVAL;
    cursor->started = 1;
    int error = tapal_blob_observe(directory, 1, &cursor->initial);
    if (error != 0) return error;
    cursor->duplicate = fcntl(directory, F_DUPFD_CLOEXEC, 0);
    if (cursor->duplicate < 0) return errno;
    cursor->directory = fdopendir(cursor->duplicate);
    if (cursor->directory == NULL) {
        /* fdopendir did not return an owned DIR. The duplicate remains held;
         * its close alone cannot attest an opaque failed libc allocation. */
        cursor->factory_uncertain = 1;
        return errno != 0 ? errno : EIO;
    }
    return 0; /* The actual DIR now owns this exact duplicate. */
}

int32_t tapal_blob_census_next_v1(void *actual_cursor, uint8_t *name,
    int32_t capacity, int32_t *length, int32_t *state)
{
    struct tapal_blob_census_cursor_v1 *cursor = actual_cursor;
    if (cursor == NULL || name == NULL || capacity != 256 || length == NULL || state == NULL ||
        cursor->directory == NULL || cursor->close_started || cursor->eof) return EINVAL;
    *length = 0; *state = 0; cursor->current = 0;
    memset(name, 0, (size_t)capacity); memset(cursor->name, 0, sizeof(cursor->name));
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(cursor->directory);
        if (entry == NULL) {
            int error = errno;
            if (error != 0) return error;
            cursor->eof = 1; *state = 3;
            return 0;
        }
        /* No d_type/d_ino permission: open the actual current name below the
         * retained directory and independently observe its descriptor. */
        size_t count = strnlen(entry->d_name, sizeof(cursor->name));
        if (count == 0 || count >= sizeof(cursor->name) || strchr(entry->d_name, '/') != NULL) return ENOTSUP;
        if (strcmp(entry->d_name, ".") == 0 || strcmp(entry->d_name, "..") == 0) continue;
        memcpy(cursor->name, entry->d_name, count);
        memcpy(name, cursor->name, count);
        struct stat status;
        if (fstatat(dirfd(cursor->directory), cursor->name, &status, AT_SYMLINK_NOFOLLOW) != 0) return errno;
        if (!S_ISDIR(status.st_mode) && !S_ISREG(status.st_mode)) return ENOTSUP;
        if (S_ISREG(status.st_mode) && (status.st_nlink != 1 || status.st_size < 0)) return ENOTSUP;
        cursor->current_directory = S_ISDIR(status.st_mode) ? 1 : 0;
        cursor->current = 1;
        *length = (int32_t)count; *state = cursor->current_directory ? 2 : 1;
        return 0;
    }
}

int32_t tapal_blob_census_open_current_v1(void *actual_cursor, int32_t *actual_descriptor,
    struct tapal_blob_source_observation_v1 *observation)
{
    struct tapal_blob_census_cursor_v1 *cursor = actual_cursor;
    if (cursor == NULL || cursor->directory == NULL || !cursor->current || cursor->close_started) return EINVAL;
    /* Original selected factory publishes the actual fd before validation A.
     * No caller-provided name or enum observation mints a reopen capability. */
    return tapal_blob_source_open_v1(dirfd(cursor->directory), cursor->name,
        cursor->current_directory, 0, actual_descriptor, observation);
}

int32_t tapal_blob_census_verify_v1(void *actual_cursor, int32_t directory)
{
    struct tapal_blob_census_cursor_v1 *cursor = actual_cursor;
    if (cursor == NULL || !cursor->started || cursor->close_started || directory < 0) return EINVAL;
    struct tapal_blob_source_observation_v1 current;
    int error = tapal_blob_observe(directory, 1, &current);
    if (error != 0) return error;
    return memcmp(&current, &cursor->initial, sizeof(current)) == 0 ? 0 : ESTALE;
}

/* Append-only pass API. The original root, DIR and duplicate remain owned;
 * rewinddir starts a fresh enumeration rather than replaying copied names.
 * Its void return is not an IO completion certificate: both actual descriptor
 * observations and each later original next/open/verify remain mandatory. */
int32_t tapal_blob_census_restart_v2(void *actual_cursor, int32_t directory)
{
    struct tapal_blob_census_cursor_v1 *cursor = actual_cursor;
    if (cursor == NULL || directory < 0 || !cursor->started || !cursor->eof || cursor->current ||
        cursor->directory == NULL || cursor->close_started || cursor->factory_uncertain || cursor->restarts >= 2)
        return EINVAL;
    int error = tapal_blob_census_verify_v1(cursor, directory);
    if (error != 0) return error;
    struct tapal_blob_source_observation_v1 actual;
    error = tapal_blob_observe(dirfd(cursor->directory), 1, &actual);
    if (error != 0) return error;
    if (memcmp(&actual, &cursor->initial, sizeof(actual)) != 0) return ESTALE;
    ++cursor->restarts; /* A failed post-operation verification is never retried. */
    rewinddir(cursor->directory);
    error = tapal_blob_census_verify_v1(cursor, directory);
    if (error != 0) { cursor->factory_uncertain = 1; return error; }
    cursor->eof = 0; cursor->current_directory = 0;
    memset(cursor->name, 0, sizeof(cursor->name));
    return 0;
}

int32_t tapal_blob_census_close_v1(void *actual_cursor)
{
    struct tapal_blob_census_cursor_v1 *cursor = actual_cursor;
    if (cursor == NULL) return EINVAL;
    if (cursor->close_started) return cursor->close_error;
    cursor->close_started = 1; /* One actual attempt; never retry a failed close. */
    if (cursor->directory != NULL) {
        if (closedir(cursor->directory) != 0) cursor->close_error = errno != 0 ? errno : EIO;
        else { cursor->directory = NULL; cursor->duplicate = -1; }
    } else if (cursor->duplicate >= 0) {
        if (close(cursor->duplicate) != 0) cursor->close_error = errno != 0 ? errno : EIO;
        else cursor->duplicate = -1;
    }
    if (cursor->factory_uncertain && cursor->close_error == 0) cursor->close_error = ENOTSUP;
    return cursor->close_error;
}

int32_t tapal_blob_census_destroy_v1(void *actual_cursor)
{
    struct tapal_blob_census_cursor_v1 *cursor = actual_cursor;
    if (cursor == NULL || !cursor->close_started || cursor->close_error != 0 ||
        cursor->directory != NULL || cursor->duplicate >= 0) return EINVAL;
    memset(cursor, 0, sizeof(*cursor)); free(cursor);
    return 0;
}

/* Distinct long-length writer ABI. No old source/capture body calls this code.
 * Every acquired output belongs to the preheld receiver, including fd zero.
 * No factory hides a close, no failed close is retried, no entry is deleted. */
#if defined(__APPLE__)
#include <sys/acl.h>
#include <sys/attr.h>
#include <stdio.h>
#elif defined(__linux__)
#include <sys/syscall.h>
#include <sys/xattr.h>
#if defined(__ANDROID__)
#include <stdio.h>
#endif
#endif
_Static_assert(sizeof(struct tapal_blob_stage_node_v2) == 48, "Stage node ABI changed");
_Static_assert(sizeof(struct tapal_blob_stage_receiver_v2) == 376, "Stage receiver ABI changed");

static int stage_v2_error(struct tapal_blob_stage_receiver_v2 *r, int error)
{
    if (r != NULL && error != 0 && r->body_error == 0 && error != r->acl_error) r->body_error = error;
    return error;
}

static int stage_v2_supported(void)
{
#if defined(__APPLE__) || (defined(__linux__) && defined(SYS_renameat2))
    return sizeof(void *) == 8 ? 0 : ENOTSUP;
#else
    return ENOTSUP;
#endif
}

static int stage_v2_acl(int fd, int directory, struct tapal_blob_stage_receiver_v2 *r)
{
    if (r->acl_error != 0 || r->acl_pointer != 0) return ESTALE;
#if defined(__APPLE__)
    errno = 0;
    acl_t acl = acl_get_fd_np(fd, ACL_TYPE_EXTENDED);
    /* Known NULL owns no allocation. On Darwin/APFS, ENOENT proves no extended
     * ACL exists; any other NULL failure stays a real body error A. */
    if (acl == NULL) return errno == ENOENT ? 0 : (errno != 0 ? errno : EIO);
    r->acl_pointer = (uint64_t)(uintptr_t)acl;
    r->acl_attempted = 0;
    int body = 0;
    if (acl_valid(acl) != 0) body = errno != 0 ? errno : EINVAL;
    else
    {
        acl_entry_t entry;
        errno = 0;
        int found = acl_get_entry(acl, ACL_FIRST_ENTRY, &entry);
        /* Apple acl_get_entry returns 0 when an entry exists and -1/EINVAL for
         * the end of a valid empty ACL (matching tapal_storage_mac_observe_v1). */
        if (found == 0) body = EACCES;
        else if (found != -1 || (errno != 0 && errno != EINVAL))
            body = errno != 0 ? errno : EINVAL;
    }
    /* First A is recorded before the actual once-only cleanup attempt. */
    if (body != 0 && r->body_error == 0) r->body_error = body;
    r->acl_attempted = 1;
    if (acl_free(acl) != 0) r->acl_error = errno != 0 ? errno : EIO;
    else r->acl_pointer = 0;
    (void)directory;
    return body != 0 ? body : r->acl_error;
#elif defined(__linux__)
    errno = 0;
    ssize_t access = fgetxattr(fd, "system.posix_acl_access", NULL, 0);
    if (access >= 0) return EACCES;
    if (errno != ENODATA) return errno != 0 ? errno : EIO;
    if (directory)
    {
        errno = 0;
        ssize_t inherited = fgetxattr(fd, "system.posix_acl_default", NULL, 0);
        if (inherited >= 0) return EACCES;
        if (errno != ENODATA) return errno != 0 ? errno : EIO;
    }
    return 0;
#else
    (void)fd; (void)directory; (void)r; return ENOTSUP;
#endif
}

static int stage_v2_observe(int fd, int directory,
    struct tapal_blob_stage_node_v2 *out, struct tapal_blob_stage_receiver_v2 *r)
{
    struct stat value;
    if (fstat(fd, &value) != 0) return errno;
    if ((directory ? !S_ISDIR(value.st_mode) : !S_ISREG(value.st_mode)) ||
        value.st_uid != geteuid() || (value.st_mode & 07000) != 0 ||
        (directory ? (value.st_mode & 0022) != 0 :
            ((value.st_mode & 07777) != 0600 || value.st_nlink != 1 || value.st_size < 0)))
        return EACCES;
#if defined(__APPLE__) && defined(SF_FIRMLINK)
    if ((value.st_flags & SF_FIRMLINK) != 0) return ENOTSUP;
#endif
    out->device = (uint64_t)value.st_dev; out->inode = (uint64_t)value.st_ino;
    out->owner = (uint64_t)value.st_uid; out->mode = (uint64_t)value.st_mode;
    int error = tapal_blob_volume(fd, &out->volume0, &out->volume1);
    if (error != 0) return error;
    return stage_v2_acl(fd, directory, r);
}

static int stage_v2_same(int fd, int directory, const struct tapal_blob_stage_node_v2 *expected,
    struct tapal_blob_stage_receiver_v2 *r)
{
    struct tapal_blob_stage_node_v2 now;
    memset(&now, 0, sizeof(now));
    int error = stage_v2_observe(fd, directory, &now, r);
    if (error != 0) return error;
    return memcmp(&now, expected, sizeof(now)) == 0 ? 0 : ESTALE;
}

static int stage_v2_edge(int parent, const char *name,
    const struct tapal_blob_stage_node_v2 *node, int directory)
{
    struct stat edge;
    if (fstatat(parent, name, &edge, AT_SYMLINK_NOFOLLOW) != 0) return errno;
    if ((directory ? !S_ISDIR(edge.st_mode) : !S_ISREG(edge.st_mode)) ||
        (uint64_t)edge.st_dev != node->device || (uint64_t)edge.st_ino != node->inode ||
        (uint64_t)edge.st_uid != node->owner || (uint64_t)edge.st_mode != node->mode)
        return ESTALE;
    return 0;
}

static int stage_v2_exclusive_volume(int fd)
{
#if defined(__APPLE__)
    struct attrlist attributes;
    memset(&attributes, 0, sizeof(attributes));
    attributes.bitmapcount = ATTR_BIT_MAP_COUNT;
    attributes.volattr = ATTR_VOL_CAPABILITIES;
    struct { uint32_t length; vol_capabilities_attr_t capabilities; } result;
    memset(&result, 0, sizeof(result));
    if (fgetattrlist(fd, &attributes, &result, sizeof(result), 0) != 0) return errno;
    if (result.length != sizeof(result) ||
        !(result.capabilities.valid[VOL_CAPABILITIES_INTERFACES] & VOL_CAP_INT_RENAME_EXCL) ||
        !(result.capabilities.capabilities[VOL_CAPABILITIES_INTERFACES] & VOL_CAP_INT_RENAME_EXCL))
        return ENOTSUP;
#else
    (void)fd;
#endif
    return 0;
}

int32_t tapal_blob_stage_open_root_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *path, const char *parent_path, const char *root_leaf)
{
    if (r == NULL || path == NULL || parent_path == NULL || path[0] != '/' ||
        parent_path[0] != '/' || !owned_leaf_valid(root_leaf) ||
        r->root >= 0 || r->profile_parent >= 0 || r->body_error != 0 || r->acl_error != 0)
        return stage_v2_error(r, EINVAL);
    int error = stage_v2_supported();
    if (error != 0) return stage_v2_error(r, error);
    struct stat before;
    if (lstat(path, &before) != 0)
    {
        if (errno != ENOENT) return stage_v2_error(r, errno);
        int parent = open(parent_path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
            O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
        if (parent < 0) return stage_v2_error(r, errno);
        r->profile_parent = parent;
        error = stage_v2_observe(parent, 1, &r->profile_parent_node, r);
        if (error != 0) return stage_v2_error(r, error);
        r->directory_attempts |= 1;
        if (mkdirat(parent, root_leaf, 0700) != 0) return stage_v2_error(r, errno);
        r->directories_created |= 1;
        int root = openat(parent, root_leaf, O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
            O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
        if (root < 0) return stage_v2_error(r, errno);
        r->root = root;
        error = stage_v2_observe(root, 1, &r->root_node, r);
        if (error == 0) error = stage_v2_edge(parent, root_leaf, &r->root_node, 1);
        if (error == 0) error = stage_v2_same(parent, 1, &r->profile_parent_node, r);
        if (error == 0 && fsync(parent) != 0) error = errno;
        return stage_v2_error(r, error);
    }
    if (!S_ISDIR(before.st_mode)) return stage_v2_error(r, ENOTDIR);
    int root = open(path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (root < 0) return stage_v2_error(r, errno);
    r->root = root;
    error = stage_v2_observe(root, 1, &r->root_node, r);
    if (error == 0 && ((uint64_t)before.st_dev != r->root_node.device ||
        (uint64_t)before.st_ino != r->root_node.inode)) error = ESTALE;
    return stage_v2_error(r, error);
}

static int stage_v2_directory(struct tapal_blob_stage_receiver_v2 *r, int parent,
    const char *leaf, int32_t *actual, struct tapal_blob_stage_node_v2 *node,
    uint32_t flag, int exclusive)
{
    if (parent < 0 || *actual >= 0 || !owned_leaf_valid(leaf)) return EINVAL;
    struct stat before;
    if (fstatat(parent, leaf, &before, AT_SYMLINK_NOFOLLOW) != 0)
    {
        if (errno != ENOENT) return errno;
        r->directory_attempts |= flag;
        if (mkdirat(parent, leaf, 0700) != 0) return errno;
        r->directories_created |= flag;
    }
    else if (exclusive) return EEXIST;
    else if (!S_ISDIR(before.st_mode)) return ENOTDIR;
    int fd = openat(parent, leaf, O_RDONLY | O_DIRECTORY | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (fd < 0) return errno;
    *actual = fd;
    int error = stage_v2_observe(fd, 1, node, r);
    if (error == 0) error = stage_v2_edge(parent, leaf, node, 1);
    if (error == 0 && node->device != r->root_node.device) error = EXDEV;
    if (error == 0 && (node->volume0 != r->root_node.volume0 ||
        node->volume1 != r->root_node.volume1)) error = EXDEV;
    if (error == 0 && (r->directories_created & flag) != 0 && fsync(parent) != 0) error = errno;
    return error;
}

int32_t tapal_blob_stage_create_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *stage_leaf, int32_t attachment, const char *namespace_leaf)
{
    if (r == NULL || r->root < 0 || r->profile_parent >= 0 || r->file >= 0 ||
        r->body_error != 0 || r->acl_error != 0 || !owned_leaf_valid(stage_leaf) ||
        (attachment != 0 && attachment != 1) || (attachment && !owned_leaf_valid(namespace_leaf)))
        return stage_v2_error(r, EINVAL);
    int error = stage_v2_same(r->root, 1, &r->root_node, r);
    if (error == 0) error = stage_v2_exclusive_volume(r->root);
    if (error == 0) error = stage_v2_directory(r, r->root, ".staging", &r->staging,
        &r->staging_node, 2, 0);
    if (error == 0) error = stage_v2_directory(r, r->root, attachment ? "attachments" : "raw",
        &r->category, &r->category_node, 4, 0);
    if (error == 0 && attachment) error = stage_v2_directory(r, r->category, namespace_leaf,
        &r->publication_namespace, &r->namespace_node, 8, 1);
    if (error != 0) return stage_v2_error(r, error);
    r->create_attempted = 1;
    int fd = openat(r->staging, stage_leaf, O_RDWR | O_CREAT | O_EXCL | O_NOFOLLOW |
        O_CLOEXEC | O_NONBLOCK | O_NOCTTY, 0600);
    if (fd < 0) return stage_v2_error(r, errno);
    r->file = fd; r->created = 1;
    error = stage_v2_observe(fd, 0, &r->file_node, r);
    if (error == 0) error = stage_v2_edge(r->staging, stage_leaf, &r->file_node, 0);
    if (error == 0 && (r->file_node.device != r->root_node.device ||
        r->file_node.volume0 != r->root_node.volume0 || r->file_node.volume1 != r->root_node.volume1))
        error = EXDEV;
    return stage_v2_error(r, error);
}

int32_t tapal_blob_stage_verify_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, int64_t expected)
{
    if (r == NULL || r->file < 0 || r->root < 0 || r->staging < 0 || r->category < 0 ||
        r->body_error != 0 || r->acl_error != 0 || expected < 0 || root_path == NULL ||
        !owned_leaf_valid(stage_leaf) || !owned_leaf_valid(final_leaf) ||
        (attachment != 0 && attachment != 1) ||
        (attachment && (r->publication_namespace < 0 || !owned_leaf_valid(namespace_leaf))))
        return stage_v2_error(r, EINVAL);
    struct stat root_edge, file;
    if (lstat(root_path, &root_edge) != 0) return stage_v2_error(r, errno);
    if (!S_ISDIR(root_edge.st_mode) || (uint64_t)root_edge.st_dev != r->root_node.device ||
        (uint64_t)root_edge.st_ino != r->root_node.inode) return stage_v2_error(r, ESTALE);
    int error = stage_v2_same(r->root, 1, &r->root_node, r);
    if (error == 0) error = stage_v2_same(r->staging, 1, &r->staging_node, r);
    if (error == 0) error = stage_v2_edge(r->root, ".staging", &r->staging_node, 1);
    if (error == 0) error = stage_v2_same(r->category, 1, &r->category_node, r);
    if (error == 0) error = stage_v2_edge(r->root, attachment ? "attachments" : "raw", &r->category_node, 1);
    if (error == 0 && attachment) error = stage_v2_same(r->publication_namespace, 1, &r->namespace_node, r);
    if (error == 0 && attachment) error = stage_v2_edge(r->category, namespace_leaf, &r->namespace_node, 1);
    if (error == 0) error = stage_v2_same(r->file, 0, &r->file_node, r);
    if (error == 0 && fstat(r->file, &file) != 0) error = errno;
    if (error == 0 && file.st_size != expected) error = ESTALE;
    if (error == 0)
    {
        off_t position = lseek(r->file, 0, SEEK_CUR);
        if (position == (off_t)-1) error = errno;
        else if ((uint64_t)position != (uint64_t)expected) error = ESTALE;
    }
    int parent = r->published ? (attachment ? r->publication_namespace : r->category) : r->staging;
    if (error == 0) error = stage_v2_edge(parent, r->published ? final_leaf : stage_leaf, &r->file_node, 0);
    if (error == 0 && r->published)
    {
        struct stat absent;
        if (fstatat(r->staging, stage_leaf, &absent, AT_SYMLINK_NOFOLLOW) == 0) error = ESTALE;
        else if (errno != ENOENT) error = errno;
    }
    return stage_v2_error(r, error);
}

int32_t tapal_blob_stage_write_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, const uint8_t *bytes,
    int32_t count, int64_t expected)
{
    if (r == NULL || r->published || count < 0 || count > 65536 ||
        (count != 0 && bytes == NULL) || expected < 0 || expected > INT64_MAX - count)
        return stage_v2_error(r, EINVAL);
    int error = tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected);
    if (error != 0) return error;
    r->last_completed = 0;
    while (r->last_completed < count)
    {
        ssize_t amount = write(r->file, bytes + r->last_completed, (size_t)(count - r->last_completed));
        if (amount < 0) return stage_v2_error(r, errno);
        if (amount == 0) return stage_v2_error(r, EIO);
        r->last_completed += amount;
        r->physical_length = expected + r->last_completed;
    }
    return tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected + count);
}

int32_t tapal_blob_stage_flush_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, int64_t expected)
{
    int error = tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected);
    if (error == 0 && fsync(r->file) != 0) error = stage_v2_error(r, errno);
    if (error == 0) error = tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected);
    if (error == 0 && fsync(r->staging) != 0) error = stage_v2_error(r, errno);
    if (error == 0) error = tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected);
    return error;
}

int32_t tapal_blob_stage_publish_v2(struct tapal_blob_stage_receiver_v2 *r,
    const char *root_path, const char *stage_leaf, int32_t attachment,
    const char *namespace_leaf, const char *final_leaf, int64_t expected)
{
    if (r == NULL || r->published) return stage_v2_error(r, EINVAL);
    int error = tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected);
    if (error != 0) return error;
    int parent = attachment ? r->publication_namespace : r->category;
    r->publish_attempted = 1;
#if defined(__APPLE__)
    int result = renameatx_np(r->staging, stage_leaf, parent, final_leaf, RENAME_EXCL);
#elif defined(__ANDROID__) && __ANDROID_API__ >= 30
    int result = renameat2(r->staging, stage_leaf, parent, final_leaf, 1U);
#elif defined(__linux__) && defined(SYS_renameat2)
    long result = syscall(SYS_renameat2, r->staging, stage_leaf, parent, final_leaf, 1U);
#else
    return stage_v2_error(r, ENOTSUP);
#endif
#if defined(__APPLE__) || (defined(__ANDROID__) && __ANDROID_API__ >= 30) || (defined(__linux__) && defined(SYS_renameat2))
    if (result != 0) return stage_v2_error(r, errno);
    r->published = 1; /* Known mutation before every fallible post-return action. */
    error = tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected);
    if (error == 0 && fsync(parent) != 0) error = stage_v2_error(r, errno);
    if (error == 0 && fsync(r->staging) != 0) error = stage_v2_error(r, errno);
    if (error == 0 && attachment && (r->directories_created & 8U) != 0 && fsync(r->category) != 0)
        error = stage_v2_error(r, errno);
    if (error == 0 && (r->directories_created & 6U) != 0 && fsync(r->root) != 0)
        error = stage_v2_error(r, errno);
    if (error == 0) error = tapal_blob_stage_verify_v2(r, root_path, stage_leaf, attachment,
        namespace_leaf, final_leaf, expected);
    return error;
#endif
}

int32_t tapal_blob_stage_close_descriptor_v2(int32_t *descriptor, int32_t *attempted, int32_t *result)
{
    if (descriptor == NULL || attempted == NULL || result == NULL) return EINVAL;
    if (*attempted) return *result;
    *attempted = 1;
    if (*descriptor < 0) { *result = 0; return 0; }
    *result = close(*descriptor) == 0 ? 0 : errno;
    if (*result == 0) *descriptor = -1;
    return *result;
}
