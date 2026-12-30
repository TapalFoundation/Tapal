#import <Foundation/Foundation.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <string.h>
#include <sys/acl.h>
#include <sys/stat.h>
#include <unistd.h>

#define TAPAL_SOUND_EXPORT __attribute__((visibility("default")))
#define TAPAL_MAX_SOUND_FILE 8388608

static int library_path(char *destination, int capacity) {
    if (destination == NULL || capacity < 2 || capacity > 16384) return EINVAL;
    destination[0] = 0;
    @autoreleasepool {
        NSArray<NSURL *> *urls = [[NSFileManager defaultManager] URLsForDirectory:NSLibraryDirectory inDomains:NSUserDomainMask];
        if (urls.count != 1 || !urls[0].isFileURL) return ENOTSUP;
        const char *path = urls[0].fileSystemRepresentation;
        if (path == NULL || path[0] != '/') return ENOTSUP;
        size_t length = strnlen(path, (size_t)capacity);
        if (length < 2 || length >= (size_t)capacity) return ENAMETOOLONG;
        memcpy(destination, path, length + 1);
        return 0;
    }
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_library_path_v1(uint8_t *destination, int32_t capacity) {
    return library_path((char *)destination, capacity);
}

static int private_acl_empty(int descriptor) {
    acl_t acl = acl_get_fd_np(descriptor, ACL_TYPE_EXTENDED);
    if (acl == NULL) return errno;
    int error = 0;
    if (acl_valid(acl) != 0) error = errno;
    else {
        acl_entry_t entry;
        errno = 0;
        int result = acl_get_entry(acl, ACL_FIRST_ENTRY, &entry);
        if (result == 0) error = EPERM;
        else if (result != -1 || errno != EINVAL) error = errno != 0 ? errno : EIO;
    }
    if (acl_free(acl) != 0 && error == 0) error = errno;
    return error;
}

static int private_directory(int descriptor) {
    struct stat status;
    if (fstat(descriptor, &status) != 0) return errno;
    if (!S_ISDIR(status.st_mode) || status.st_uid != geteuid() ||
        (status.st_mode & 07777) != 0700) return EPERM;
    return private_acl_empty(descriptor);
}

/* Exact Foundation path only. The retained Sounds descriptor is 0700, owner-only,
 * and no-follow at its own edge. No path-based adoption or deletion is provided. */
TAPAL_SOUND_EXPORT int32_t tapal_sound_open_directory_v1(const char *candidate,
    int32_t create, int32_t *descriptor) {
    if (descriptor == NULL) return EINVAL;
    *descriptor = -1;
    if (candidate == NULL || (create != 0 && create != 1)) return EINVAL;
    char expected[4096];
    int error = library_path(expected, sizeof(expected));
    if (error != 0) return error;
    if (strcmp(candidate, expected) != 0) return EPERM;
    int library = open(expected, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (library < 0) return errno;
    struct stat status;
    if (fstat(library, &status) != 0) error = errno;
    else if (!S_ISDIR(status.st_mode) || status.st_uid != geteuid() ||
        (status.st_mode & 0022) != 0) error = EPERM;
    if (error == 0) error = private_acl_empty(library);
    if (error == 0 && create != 0 && mkdirat(library, "Sounds", 0700) != 0 && errno != EEXIST)
        error = errno;
    int sounds = -1;
    if (error == 0) {
        sounds = openat(library, "Sounds", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
        if (sounds < 0) error = errno;
    }
    if (error == 0) error = private_directory(sounds);
    if (error == 0) {
        struct stat edge, opened;
        if (fstatat(library, "Sounds", &edge, AT_SYMLINK_NOFOLLOW) != 0 ||
            fstat(sounds, &opened) != 0) error = errno;
        else if (edge.st_dev != opened.st_dev || edge.st_ino != opened.st_ino) error = ESTALE;
    }
    (void)close(library);
    if (error != 0) { if (sounds >= 0) (void)close(sounds); return error; }
    *descriptor = sounds;
    return 0;
}

static int imported_leaf_valid(const char *leaf) {
    if (leaf == NULL || strnlen(leaf, 52) != 51 || strncmp(leaf, "tapal-imported-", 15) != 0 ||
        strcmp(leaf + 47, ".wav") != 0) return 0;
    for (int index = 15; index < 47; index++)
        if (!((leaf[index] >= '0' && leaf[index] <= '9') ||
              (leaf[index] >= 'a' && leaf[index] <= 'f'))) return 0;
    return 1;
}

static int sounds_edge_current(int32_t sounds) {
    char path[4096];
    int error = library_path(path, sizeof(path));
    if (error != 0) return error;
    int library = open(path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (library < 0) return errno;
    struct stat edge, opened;
    if (fstatat(library, "Sounds", &edge, AT_SYMLINK_NOFOLLOW) != 0 ||
        fstat(sounds, &opened) != 0) error = errno;
    else if (!S_ISDIR(edge.st_mode) || edge.st_dev != opened.st_dev || edge.st_ino != opened.st_ino)
        error = ESTALE;
    (void)close(library);
    return error;
}

static int admitted_regular(int descriptor, int32_t parent, const char *leaf, int64_t *length) {
    struct stat file, edge;
    if (fstat(descriptor, &file) != 0) return errno;
    if (fstatat(parent, leaf, &edge, AT_SYMLINK_NOFOLLOW) != 0) return errno;
    if (!S_ISREG(file.st_mode) || file.st_uid != geteuid() || file.st_nlink != 1 ||
        (file.st_mode & 07777) != 0600 || file.st_size < 44 || file.st_size > TAPAL_MAX_SOUND_FILE ||
        file.st_dev != edge.st_dev || file.st_ino != edge.st_ino ||
        file.st_size != edge.st_size || edge.st_mode != file.st_mode || edge.st_uid != file.st_uid)
        return ESTALE;
    int error = private_acl_empty(descriptor);
    if (error != 0) return error;
    *length = file.st_size;
    return 0;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_open_imported_v1(int32_t parent,
    const char *leaf, int32_t *descriptor, int64_t *length) {
    if (descriptor == NULL || length == NULL || !imported_leaf_valid(leaf)) return EINVAL;
    *descriptor = -1; *length = 0;
    int error = private_directory(parent);
    if (error == 0) error = sounds_edge_current(parent);
    if (error != 0) return error;
    int file = openat(parent, leaf, O_RDONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (file < 0) return errno;
    error = admitted_regular(file, parent, leaf, length);
    if (error != 0) { (void)close(file); return error; }
    *descriptor = file;
    return 0;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_verify_imported_v1(int32_t parent,
    int32_t descriptor, const char *leaf, int64_t expected_length) {
    if (!imported_leaf_valid(leaf) || expected_length < 44 || expected_length > TAPAL_MAX_SOUND_FILE)
        return EINVAL;
    int error = private_directory(parent);
    if (error == 0) error = sounds_edge_current(parent);
    if (error != 0) return error;
    int64_t actual_length = 0;
    error = admitted_regular(descriptor, parent, leaf, &actual_length);
    return error != 0 ? error : actual_length == expected_length ? 0 : ESTALE;
}

/* Count retained imported leaves without pathname enumeration or deletion.
 * Caller serializes imports within its process; another same-UID writer requires
 * a separate sandbox/exclusion proof and must not be claimed here. */
TAPAL_SOUND_EXPORT int32_t tapal_sound_capacity_v1(int32_t parent, int64_t incoming) {
    if (incoming < 44 || incoming > TAPAL_MAX_SOUND_FILE) return EINVAL;
    int error = private_directory(parent);
    if (error == 0) error = sounds_edge_current(parent);
    if (error != 0) return error;
    int copy = fcntl(parent, F_DUPFD_CLOEXEC, 0);
    if (copy < 0) return errno;
    DIR *directory = fdopendir(copy);
    if (directory == NULL) { error = errno; (void)close(copy); return error; }
    int count = 0;
    int64_t total = 0;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(directory);
        if (entry == NULL) { if (errno != 0) error = errno; break; }
        if (!imported_leaf_valid(entry->d_name)) continue;
        struct stat status;
        if (fstatat(parent, entry->d_name, &status, AT_SYMLINK_NOFOLLOW) != 0) {
            error = errno; break;
        }
        if (!S_ISREG(status.st_mode) || status.st_uid != geteuid() ||
            (status.st_mode & 07777) != 0600 || status.st_nlink != 1 ||
            status.st_size < 0 || status.st_size > TAPAL_MAX_SOUND_FILE) {
            error = ESTALE; break;
        }
        count++;
        total += status.st_size;
        if (count >= 8 || total + incoming > 16 * 1024 * 1024) {
            error = ENOSPC; break;
        }
    }
    if (closedir(directory) != 0 && error == 0) error = errno;
    return error;
}

/* Existing-only selected capture. These additions never create Sounds, publish
 * a file, adopt an external descriptor or change the ordinary import entrypoints.
 * Managed caller retains the actual context before start, holds the same ImportGate
 * through close, and separately qualifies the resolved Foundation/SDK target. */
#include <sys/mount.h>

struct tapal_sound_capture_entry {
    int descriptor;
    int close_attempted;
    int close_error;
    char name[52];
    struct stat observed;
};

@interface TapalSoundCaptureContext : NSObject {
@public
    NSArray<NSURL *> *libraries;
    NSURL *library_url;
    NSException *native_exception;
    char path[4096];
    int library;
    int sounds;
    int duplicate;
    DIR *directory;
    acl_t acl;
    int acl_free_attempted;
    int acl_free_error;
    int directory_close_attempted;
    int directory_close_error;
    int duplicate_close_attempted;
    int duplicate_close_error;
    int sounds_close_attempted;
    int sounds_close_error;
    int library_close_attempted;
    int library_close_error;
    int retirement_error;
    int started;
    int absent;
    int eof;
    int count;
    struct stat library_observed;
    struct stat sounds_observed;
    struct tapal_sound_capture_entry entries[8];
}
@end
@implementation TapalSoundCaptureContext
- (instancetype)init {
    self = [super init];
    if (self != nil) {
        library = sounds = duplicate = -1;
        for (int i = 0; i < 8; i++) entries[i].descriptor = -1;
    }
    return self;
}
@end

static int capture_close_descriptor(int *descriptor, int *attempted, int *cached) {
    if (*attempted) return *cached;
    *attempted = 1;
    if (*descriptor < 0) return 0;
    if (close(*descriptor) != 0) { *cached = errno != 0 ? errno : EIO; return *cached; }
    *descriptor = -1;
    return 0;
}
static int capture_same_directory(const struct stat *a, const struct stat *b, int include_time) {
    return S_ISDIR(a->st_mode) && S_ISDIR(b->st_mode) && a->st_dev == b->st_dev &&
        a->st_ino == b->st_ino && a->st_mode == b->st_mode && a->st_uid == b->st_uid &&
        (!include_time || (a->st_mtimespec.tv_sec == b->st_mtimespec.tv_sec &&
        a->st_mtimespec.tv_nsec == b->st_mtimespec.tv_nsec &&
        a->st_ctimespec.tv_sec == b->st_ctimespec.tv_sec && a->st_ctimespec.tv_nsec == b->st_ctimespec.tv_nsec));
}
static int capture_same_file(const struct stat *a, const struct stat *b) {
    return S_ISREG(a->st_mode) && S_ISREG(b->st_mode) && a->st_dev == b->st_dev &&
        a->st_ino == b->st_ino && a->st_mode == b->st_mode && a->st_uid == b->st_uid &&
        a->st_nlink == b->st_nlink && a->st_size == b->st_size &&
        a->st_mtimespec.tv_sec == b->st_mtimespec.tv_sec && a->st_mtimespec.tv_nsec == b->st_mtimespec.tv_nsec &&
        a->st_ctimespec.tv_sec == b->st_ctimespec.tv_sec && a->st_ctimespec.tv_nsec == b->st_ctimespec.tv_nsec;
}
static int capture_private_acl(TapalSoundCaptureContext *c, int fd) {
    if (c->acl != NULL || c->retirement_error != 0) return EBUSY;
    c->acl_free_attempted = c->acl_free_error = 0;
    c->acl = acl_get_fd_np(fd, ACL_TYPE_EXTENDED); // Actual allocation retained before validation.
    if (c->acl == NULL) return errno != 0 ? errno : EIO;
    int body = 0;
    if (acl_valid(c->acl) != 0) body = errno != 0 ? errno : EIO;
    else {
        acl_entry_t entry;
        errno = 0;
        int result = acl_get_entry(c->acl, ACL_FIRST_ENTRY, &entry);
        if (result == 0) body = EPERM;
        else if (result != -1 || errno != EINVAL) body = errno != 0 ? errno : EIO;
    }
    c->acl_free_attempted = 1;
    if (acl_free(c->acl) != 0) {
        c->acl_free_error = errno != 0 ? errno : EIO;
        if (c->retirement_error == 0) c->retirement_error = c->acl_free_error;
        // The exact failed allocation stays held; never retry this acl_free.
    } else c->acl = NULL;
    return body; // Raw body A is distinct from cached physical retirement B.
}
static int capture_local_volume(int fd) {
    struct statfs fs;
    if (fstatfs(fd, &fs) != 0) return errno != 0 ? errno : EIO;
    if (strncmp(fs.f_fstypename, "apfs", sizeof(fs.f_fstypename)) != 0 || (fs.f_flags & MNT_LOCAL) == 0 ||
        (fs.f_flags & (MNT_UNION | MNT_UNKNOWNPERMISSIONS | MNT_AUTOMOUNTED)) != 0) return ENOTSUP;
    return 0;
}
static int capture_current_root(TapalSoundCaptureContext *c) {
    struct stat now, edge;
    if (c->library < 0 || fstat(c->library, &now) != 0) return errno != 0 ? errno : EIO;
    if (lstat(c->path, &edge) != 0) return errno != 0 ? errno : EIO;
    if (!capture_same_directory(&c->library_observed, &now, 1) || !capture_same_directory(&now, &edge, 1)) return ESTALE;
    if (c->absent) {
        errno = 0;
        if (fstatat(c->library, "Sounds", &edge, AT_SYMLINK_NOFOLLOW) == 0) return ESTALE;
        return errno == ENOENT ? 0 : errno != 0 ? errno : EIO;
    }
    if (c->sounds < 0 || fstat(c->sounds, &now) != 0 ||
        fstatat(c->library, "Sounds", &edge, AT_SYMLINK_NOFOLLOW) != 0) return errno != 0 ? errno : EIO;
    if (!capture_same_directory(&c->sounds_observed, &now, 1) || !capture_same_directory(&now, &edge, 1))
        return ESTALE;
    return 0;
}
static int capture_read_entry(TapalSoundCaptureContext *c, int index, struct tapal_sound_capture_entry *entry) {
    (void)index;
    entry->descriptor = openat(c->sounds, entry->name,
        O_RDONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
    if (entry->descriptor < 0) return errno != 0 ? errno : EIO;
    struct stat edge;
    if (fstat(entry->descriptor, &entry->observed) != 0 ||
        fstatat(c->sounds, entry->name, &edge, AT_SYMLINK_NOFOLLOW) != 0) return errno != 0 ? errno : EIO;
    struct stat *s = &entry->observed;
    if (!S_ISREG(s->st_mode) || s->st_uid != geteuid() || s->st_nlink != 1 ||
        (s->st_mode & 07777) != 0600 || s->st_size < 44 || s->st_size > TAPAL_MAX_SOUND_FILE ||
        s->st_dev != c->sounds_observed.st_dev || !capture_same_file(s, &edge)) return ESTALE;
    return capture_private_acl(c, entry->descriptor);
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_create_v1(void **actual) {
    if (actual == NULL || *actual != NULL) return EINVAL;
    @try {
        TapalSoundCaptureContext *created = [[TapalSoundCaptureContext alloc] init];
        if (created == nil) return ENOMEM;
        *actual = (__bridge_retained void *)created;
        return 0;
    } @catch (NSException *error) {
        (void)error;
        // No returned receiver is not physical proof. Managed factory intent remains held.
        return EIO;
    }
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_start_v1(void *actual, int32_t *state, int32_t *retirement) {
    if (actual == NULL || state == NULL || retirement == NULL) return EINVAL;
    TapalSoundCaptureContext *c = (__bridge TapalSoundCaptureContext *)actual;
    if (c->started) return EBUSY;
    c->started = 1; *state = 0; *retirement = 0;
    int body = 0;
    @try {
        c->libraries = [[NSFileManager defaultManager] URLsForDirectory:NSLibraryDirectory inDomains:NSUserDomainMask];
        if (c->libraries.count != 1) body = ENOTSUP;
        if (body == 0) {
            c->library_url = c->libraries[0];
            if (!c->library_url.isFileURL) body = ENOTSUP;
        }
        if (body == 0) {
            const char *path = c->library_url.fileSystemRepresentation; // Borrowed from the held exact NSURL.
            size_t size = path == NULL ? 0 : strnlen(path, sizeof(c->path));
            if (size < 2 || size >= sizeof(c->path) || path[0] != '/') body = ENAMETOOLONG;
            else memcpy(c->path, path, size + 1);
        }
        if (body == 0) {
            c->library = open(c->path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
            if (c->library < 0) body = errno != 0 ? errno : EIO;
        }
        if (body == 0 && fstat(c->library, &c->library_observed) != 0) body = errno != 0 ? errno : EIO;
        if (body == 0 && (!S_ISDIR(c->library_observed.st_mode) || c->library_observed.st_uid != geteuid() ||
            (c->library_observed.st_mode & 0022) != 0)) body = EPERM;
        if (body == 0) body = capture_private_acl(c, c->library);
        if (body == 0 && c->retirement_error == 0) body = capture_local_volume(c->library);
        if (body == 0 && c->retirement_error == 0) {
            c->sounds = openat(c->library, "Sounds", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
            if (c->sounds < 0) {
                if (errno == ENOENT) c->absent = 1;
                else body = errno != 0 ? errno : EIO;
            }
        }
        if (body == 0 && c->retirement_error == 0 && !c->absent) {
            if (fstat(c->sounds, &c->sounds_observed) != 0) body = errno != 0 ? errno : EIO;
            else if (!S_ISDIR(c->sounds_observed.st_mode) || c->sounds_observed.st_uid != geteuid() ||
                (c->sounds_observed.st_mode & 07777) != 0700) body = EPERM;
            if (body == 0 && c->sounds_observed.st_dev != c->library_observed.st_dev) body = ENOTSUP;
            if (body == 0) body = capture_private_acl(c, c->sounds);
            if (body == 0 && c->retirement_error == 0) body = capture_local_volume(c->sounds);
        }
        if (body == 0 && c->retirement_error == 0) body = capture_current_root(c);
        if (body == 0 && c->retirement_error == 0 && !c->absent) {
            c->duplicate = fcntl(c->sounds, F_DUPFD_CLOEXEC, 0);
            if (c->duplicate < 0) body = errno != 0 ? errno : EIO;
            else {
                c->directory = fdopendir(c->duplicate);
                if (c->directory == NULL) body = errno != 0 ? errno : EIO;
                else c->duplicate = -1; // Exactly this successful DIR now owns the actual duplicate.
            }
        }
    } @catch (NSException *error) {
        c->native_exception = error; body = EIO;
        // The actual Foundation exception leaves hidden SDK/ARC work unqualified.
        // Preserve the exact context and native children; exception type is no close receipt.
        if (c->retirement_error == 0) c->retirement_error = EIO;
    }
    *retirement = c->retirement_error;
    if (body == 0 && *retirement == 0) *state = c->absent ? 2 : 1;
    return body;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_library_v1(void *actual, uint8_t *destination, int32_t capacity) {
    if (actual == NULL || destination == NULL || capacity < 2 || capacity > 16384) return EINVAL;
    TapalSoundCaptureContext *c = (__bridge TapalSoundCaptureContext *)actual;
    size_t length = strnlen(c->path, sizeof(c->path));
    if (!c->started || c->library < 0 || length < 2 || length >= (size_t)capacity) return EINVAL;
    memcpy(destination, c->path, length + 1); return 0;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_next_v1(void *actual, uint8_t *name,
    int32_t capacity, int32_t *state, int64_t *length, int32_t *retirement) {
    if (actual == NULL || name == NULL || capacity < 52 || state == NULL || length == NULL || retirement == NULL)
        return EINVAL;
    TapalSoundCaptureContext *c = (__bridge TapalSoundCaptureContext *)actual;
    *state = 0; *length = 0; *retirement = c->retirement_error; name[0] = 0;
    if (!c->started || c->directory == NULL || c->absent || c->eof || *retirement != 0) return EBUSY;
    int body = capture_current_root(c);
    if (body != 0) return body;
    errno = 0;
    struct dirent *borrowed = readdir(c->directory);
    if (borrowed == NULL) {
        if (errno != 0) return errno;
        c->eof = 1;
        return capture_current_root(c);
    }
    size_t size = strnlen(borrowed->d_name, 256);
    if (size >= 256) return ENAMETOOLONG;
    if (size < 15 || strncmp(borrowed->d_name, "tapal-imported-", 15) != 0) { *state = 2; return 0; }
    if (!imported_leaf_valid(borrowed->d_name)) return EINVAL;
    if (c->count >= 8) return ENOSPC;
    struct tapal_sound_capture_entry *entry = &c->entries[c->count];
    memcpy(entry->name, borrowed->d_name, 52); // Copy before readdir can overwrite the borrowed entry.
    body = capture_read_entry(c, c->count, entry);
    *retirement = c->retirement_error;
    if (body != 0 || *retirement != 0) return body;
    memcpy(name, entry->name, 52); *length = entry->observed.st_size;
    c->count++; *state = 1; return 0;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_verify_v1(void *actual, int32_t *retirement) {
    if (actual == NULL || retirement == NULL) return EINVAL;
    TapalSoundCaptureContext *c = (__bridge TapalSoundCaptureContext *)actual;
    *retirement = c->retirement_error;
    if (!c->started || *retirement != 0) return EBUSY;
    int body = capture_current_root(c);
    if (body != 0 || c->absent) return body;
    if (!c->eof) return EBUSY;
    for (int i = 0; i < c->count; i++) {
        struct stat now, edge;
        struct tapal_sound_capture_entry *entry = &c->entries[i];
        if (fstat(entry->descriptor, &now) != 0 || fstatat(c->sounds, entry->name, &edge, AT_SYMLINK_NOFOLLOW) != 0)
            return errno != 0 ? errno : EIO;
        if (!capture_same_file(&entry->observed, &now) || !capture_same_file(&now, &edge)) return ESTALE;
    }
    return 0;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_match_v1(void *actual, int32_t borrowed,
    int32_t index, int64_t length, int32_t *retirement) {
    if (actual == NULL || borrowed < 0 || index < 0 || index >= 8 || retirement == NULL) return EINVAL;
    TapalSoundCaptureContext *c = (__bridge TapalSoundCaptureContext *)actual;
    *retirement = c->retirement_error;
    if (index >= c->count || !c->eof || *retirement != 0) return EBUSY;
    int body = capture_current_root(c);
    if (body != 0) return body;
    struct stat now, edge;
    struct tapal_sound_capture_entry *entry = &c->entries[index];
    if (fstat(borrowed, &now) != 0 || fstatat(c->sounds, entry->name, &edge, AT_SYMLINK_NOFOLLOW) != 0)
        return errno != 0 ? errno : EIO;
    if (length != entry->observed.st_size || !capture_same_file(&entry->observed, &now) ||
        !capture_same_file(&now, &edge)) return ESTALE;
    body = capture_private_acl(c, borrowed);
    *retirement = c->retirement_error;
    return body;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_close_v1(void *actual) {
    if (actual == NULL) return EINVAL;
    TapalSoundCaptureContext *c = (__bridge TapalSoundCaptureContext *)actual;
    // A real Foundation exception leaves internal producers unqualified under
    // the ordinary ARC target; retain this actual receiver and all native children.
    if (c->native_exception != nil) return c->retirement_error != 0 ? c->retirement_error : EIO;
    // Any failed ACL attempt keeps its concrete allocation and dependent descriptors.
    if (c->acl != NULL) {
        if (!c->acl_free_attempted) {
            c->acl_free_attempted = 1;
            if (acl_free(c->acl) != 0) c->acl_free_error = errno != 0 ? errno : EIO;
            else c->acl = NULL;
        }
        if (c->acl_free_error != 0) return c->acl_free_error;
    }
    for (int i = 7; i >= 0; i--) {
        struct tapal_sound_capture_entry *entry = &c->entries[i];
        int error = capture_close_descriptor(&entry->descriptor, &entry->close_attempted, &entry->close_error);
        if (error != 0) return error;
    }
    if (c->directory != NULL) {
        if (!c->directory_close_attempted) {
            c->directory_close_attempted = 1;
            if (closedir(c->directory) != 0) c->directory_close_error = errno != 0 ? errno : EIO;
            else c->directory = NULL;
        }
        if (c->directory_close_error != 0) return c->directory_close_error;
    }
    int error = capture_close_descriptor(&c->duplicate, &c->duplicate_close_attempted, &c->duplicate_close_error);
    if (error == 0) error = capture_close_descriptor(&c->sounds, &c->sounds_close_attempted, &c->sounds_close_error);
    if (error == 0) error = capture_close_descriptor(&c->library, &c->library_close_attempted, &c->library_close_error);
    return error != 0 ? error : c->retirement_error;
}

TAPAL_SOUND_EXPORT int32_t tapal_sound_capture_destroy_v1(void *actual) {
    if (actual == NULL) return EINVAL;
    TapalSoundCaptureContext *c = (__bridge TapalSoundCaptureContext *)actual;
    if (c->acl != NULL || c->directory != NULL || c->duplicate >= 0 || c->sounds >= 0 || c->library >= 0 ||
        c->retirement_error != 0) return EBUSY;
    for (int i = 0; i < 8; i++) if (c->entries[i].descriptor >= 0) return EBUSY;
    @try { CFRelease((CFTypeRef)actual); return 0; }
    @catch (NSException *error) { (void)error; return EIO; } // Actual release uncertainty, never a retry grant.
}

/* Selected publication. Independent physical child of the genuine Data writer.
 * No ordinary function above changes. Write admission does NOT inherit the
 * read-only capture's APFS/time-stability restrictions. No path adoption/unlink. */
#include "tapal_source.h"

struct sound_import_file {
    int fd, close_attempted, close_error;
    char leaf[52];
    int64_t length;
};
@interface TapalSoundImportContext : NSObject {
@public
    NSArray<NSURL *> *libraries;
    NSURL *library_url;
    NSException *native_exception;
    char path[4096], candidate_leaf[52];
    int library, sounds, candidate, candidate_parent, duplicate;
    DIR *directory;
    acl_t acl;
    int acl_attempted, acl_error, directory_attempted, directory_error;
    int library_attempted, library_error, sounds_attempted, sounds_error;
    int candidate_attempted, candidate_error, parent_attempted, parent_error;
    int duplicate_attempted, duplicate_error, retirement_error, started, close_attempted, close_error;
    struct sound_import_file reads[3];
    struct tapal_owned_capture_identity_v1 identity;
}
@end
@implementation TapalSoundImportContext
- (instancetype)init {
    self = [super init];
    if (self) {
        library = sounds = candidate = candidate_parent = duplicate = -1;
        for (int i = 0; i < 3; ++i) reads[i].fd = -1;
    }
    return self;
}
@end
static int import_errno(void) { return errno != 0 ? errno : EIO; }
static TapalSoundImportContext *import_context(void *opaque) { return (__bridge TapalSoundImportContext *)opaque; }
static int import_close_fd(int *fd, int *attempted, int *error) {
    if (*attempted) return *error;
    *attempted = 1;
    if (*fd >= 0) {
        if (close(*fd) != 0) *error = import_errno();
        else *fd = -1;
    }
    return *error; // Never retry EINTR or a failed close against reused descriptor numbers.
}
static int import_acl(TapalSoundImportContext *c, int fd) {
    if (c->acl != NULL || c->retirement_error != 0) return EBUSY;
    c->acl_attempted = c->acl_error = 0;
    c->acl = acl_get_fd_np(fd, ACL_TYPE_EXTENDED); // Actual allocation before any validator.
    if (c->acl == NULL) return import_errno();
    int body = 0;
    if (acl_valid(c->acl) != 0) body = import_errno();
    else {
        acl_entry_t entry; errno = 0;
        int result = acl_get_entry(c->acl, ACL_FIRST_ENTRY, &entry);
        if (result == 0) body = EPERM;
        else if (result != -1 || errno != EINVAL) body = import_errno();
    }
    c->acl_attempted = 1;
    if (acl_free(c->acl) != 0) {
        c->acl_error = import_errno();
        if (c->retirement_error == 0) c->retirement_error = c->acl_error;
    } else c->acl = NULL;
    return body; // A and actual cached physical B have separate output slots.
}
static int import_private_directory(TapalSoundImportContext *c, int fd) {
    struct stat s;
    if (fstat(fd, &s) != 0) return import_errno();
    if (!S_ISDIR(s.st_mode) || s.st_uid != geteuid() || (s.st_mode & 07777) != 0700) return EPERM;
    return import_acl(c, fd);
}
static int import_root_current(TapalSoundImportContext *c) {
    if (!c->started || c->library < 0 || c->sounds < 0 || c->retirement_error != 0) return EBUSY;
    struct stat library, library_edge, sounds, edge;
    if (fstat(c->library, &library) != 0 || lstat(c->path, &library_edge) != 0 ||
        fstat(c->sounds, &sounds) != 0 || fstatat(c->library, "Sounds", &edge, AT_SYMLINK_NOFOLLOW) != 0)
        return import_errno();
    if (!S_ISDIR(library.st_mode) || library.st_uid != geteuid() || (library.st_mode & 0022) != 0 ||
        library.st_dev != library_edge.st_dev || library.st_ino != library_edge.st_ino ||
        !S_ISDIR(edge.st_mode) || sounds.st_dev != edge.st_dev || sounds.st_ino != edge.st_ino) return ESTALE;
    return import_private_directory(c, c->sounds);
}
static int import_admitted(TapalSoundImportContext *c, struct sound_import_file *r, int64_t *length) {
    struct stat file, edge;
    if (fstat(r->fd, &file) != 0 || fstatat(c->sounds, r->leaf, &edge, AT_SYMLINK_NOFOLLOW) != 0) return import_errno();
    if (!S_ISREG(file.st_mode) || file.st_uid != geteuid() || file.st_nlink != 1 ||
        (file.st_mode & 07777) != 0600 || file.st_size < 44 || file.st_size > TAPAL_MAX_SOUND_FILE ||
        file.st_dev != edge.st_dev || file.st_ino != edge.st_ino || file.st_size != edge.st_size ||
        file.st_mode != edge.st_mode || file.st_uid != edge.st_uid) return ESTALE;
    int error = import_acl(c, r->fd);
    if (error == 0) *length = file.st_size;
    return error;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_create_v1(void **out_context) {
    if (out_context == NULL) return EINVAL; *out_context = NULL;
    @try {
        TapalSoundImportContext *c = [TapalSoundImportContext new];
        if (c == nil) return ENOMEM;
        *out_context = (__bridge_retained void *)c; // Before Foundation/native effects in start.
        return 0;
    } @catch (NSException *error) { (void)error; return EIO; }
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_start_v1(void *opaque, int32_t *retirement) {
    if (opaque == NULL || retirement == NULL) return EINVAL;
    TapalSoundImportContext *c = import_context(opaque);
    if (c->started || c->close_attempted) return EBUSY; c->started = 1;
    int error = 0;
    @try {
        c->libraries = [[NSFileManager defaultManager] URLsForDirectory:NSLibraryDirectory inDomains:NSUserDomainMask];
        if (c->libraries.count != 1) return ENOTSUP;
        c->library_url = c->libraries[0];
        if (!c->library_url.isFileURL) return ENOTSUP;
        const char *borrowed = c->library_url.fileSystemRepresentation;
        if (borrowed == NULL || borrowed[0] != '/') return ENOTSUP;
        size_t length = strnlen(borrowed, sizeof(c->path));
        if (length < 2 || length >= sizeof(c->path)) return ENAMETOOLONG;
        memcpy(c->path, borrowed, length + 1);
        c->library = open(c->path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
        if (c->library < 0) return import_errno();
        struct stat s;
        if (fstat(c->library, &s) != 0) error = import_errno();
        else if (!S_ISDIR(s.st_mode) || s.st_uid != geteuid() || (s.st_mode & 0022) != 0) error = EPERM;
        if (error == 0) error = import_acl(c, c->library);
        if (error == 0 && c->retirement_error == 0 && mkdirat(c->library, "Sounds", 0700) != 0 && errno != EEXIST) error = import_errno();
        if (error == 0 && c->retirement_error == 0) {
            c->sounds = openat(c->library, "Sounds", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
            if (c->sounds < 0) error = import_errno();
        }
        if (error == 0 && c->retirement_error == 0) error = import_root_current(c);
    } @catch (NSException *exception) { c->native_exception = exception; error = EIO; }
    *retirement = c->retirement_error; return error;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_open_read_v1(void *opaque, const char *leaf, int32_t slot,
    int64_t *length, int32_t *retirement) {
    if (opaque == NULL || length == NULL || retirement == NULL || slot < 0 || slot >= 3 || !imported_leaf_valid(leaf)) return EINVAL;
    TapalSoundImportContext *c = import_context(opaque); struct sound_import_file *r = &c->reads[slot];
    *length = 0;
    if (c->close_attempted || r->fd >= 0 || r->close_attempted) return EBUSY;
    memcpy(r->leaf, leaf, 52);
    int error = import_root_current(c);
    if (error == 0 && c->retirement_error == 0) {
        r->fd = openat(c->sounds, r->leaf, O_RDONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY);
        if (r->fd < 0) error = import_errno();
        else error = import_admitted(c, r, &r->length);
    }
    if (error == 0) *length = r->length;
    *retirement = c->retirement_error; return error;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_read_admitted_v1(void *opaque, int32_t slot,
    int64_t offset, uint8_t *bytes, int32_t count) {
    if (opaque == NULL || slot < 0 || slot >= 3 || bytes == NULL || count < 1 || count > 65536) return EINVAL;
    TapalSoundImportContext *c = import_context(opaque); struct sound_import_file *r = &c->reads[slot];
    if (c->close_attempted || c->retirement_error != 0 || r->fd < 0 || offset < 0 || offset > r->length || count > r->length - offset) return EINVAL;
    int done = 0;
    while (done < count) {
        ssize_t n = pread(r->fd, bytes + done, (size_t)(count - done), (off_t)(offset + done));
        if (n < 0) return import_errno(); if (n == 0) return EIO; done += (int)n;
    }
    return 0;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_verify_read_v1(void *opaque, int32_t slot,
    int64_t length, int32_t *retirement) {
    if (opaque == NULL || slot < 0 || slot >= 3 || retirement == NULL) return EINVAL;
    TapalSoundImportContext *c = import_context(opaque); struct sound_import_file *r = &c->reads[slot];
    int error = c->close_attempted ? EBUSY : import_root_current(c); int64_t actual = 0;
    if (error == 0 && c->retirement_error == 0) error = import_admitted(c, r, &actual);
    if (error == 0 && actual != length) error = ESTALE;
    *retirement = c->retirement_error; return error;
}
static int import_close_directory(TapalSoundImportContext *c) {
    if (c->directory_attempted) return c->directory_error; c->directory_attempted = 1;
    if (c->directory != NULL) {
        if (closedir(c->directory) != 0) c->directory_error = import_errno();
        else { c->directory = NULL; c->duplicate = -1; }
    } else c->directory_error = import_close_fd(&c->duplicate, &c->duplicate_attempted, &c->duplicate_error);
    if (c->directory_error != 0 && c->retirement_error == 0) c->retirement_error = c->directory_error;
    return c->directory_error;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_capacity_v1(void *opaque, int64_t incoming, int32_t *retirement) {
    if (opaque == NULL || retirement == NULL || incoming < 44 || incoming > TAPAL_MAX_SOUND_FILE) return EINVAL;
    TapalSoundImportContext *c = import_context(opaque);
    int error = c->close_attempted ? EBUSY : import_root_current(c);
    if (error == 0 && c->retirement_error == 0) {
        c->duplicate = fcntl(c->sounds, F_DUPFD_CLOEXEC, 0);
        if (c->duplicate < 0) error = import_errno();
        else {
            c->directory = fdopendir(c->duplicate); // Failure leaves original duplicate owned by this context.
            if (c->directory == NULL) error = import_errno();
            else {
                int count = 0; int64_t total = 0;
                for (;;) {
                    errno = 0; struct dirent *entry = readdir(c->directory);
                    if (entry == NULL) { if (errno != 0) error = import_errno(); break; }
                    if (!imported_leaf_valid(entry->d_name)) continue;
                    struct stat status;
                    if (fstatat(c->sounds, entry->d_name, &status, AT_SYMLINK_NOFOLLOW) != 0) { error = import_errno(); break; }
                    if (!S_ISREG(status.st_mode) || status.st_uid != geteuid() || (status.st_mode & 07777) != 0600 ||
                        status.st_nlink != 1 || status.st_size < 0 || status.st_size > TAPAL_MAX_SOUND_FILE) { error = ESTALE; break; }
                    count++; total += status.st_size;
                    if (count >= 8 || total + incoming > 16 * 1024 * 1024) { error = ENOSPC; break; }
                }
            }
            (void)import_close_directory(c); // Cached actual B independent from earlier body/capacity outcome.
        }
    }
    *retirement = c->retirement_error; return error;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_candidate_v1(void *opaque, const char *leaf,
    int32_t *disposition, int32_t *retirement) {
    if (opaque == NULL || disposition == NULL || retirement == NULL || !imported_leaf_valid(leaf)) return EINVAL;
    TapalSoundImportContext *c = import_context(opaque);
    if (c->candidate >= 0 || c->candidate_parent >= 0 || c->close_attempted) return EBUSY;
    memcpy(c->candidate_leaf, leaf, 52); *disposition = 0;
    int error = import_root_current(c);
    if (error == 0 && c->retirement_error == 0) {
        c->candidate_parent = fcntl(c->sounds, F_DUPFD_CLOEXEC, 0);
        if (c->candidate_parent < 0) error = import_errno();
        else {
            struct stat parent;
            if (fstat(c->candidate_parent, &parent) != 0) error = import_errno();
            else {
                c->identity.parent_device = (uint64_t)parent.st_dev; c->identity.parent_inode = (uint64_t)parent.st_ino;
                *disposition = 1; // Known create-attempt fact before actual system call/postchecks.
                c->candidate = openat(c->candidate_parent, c->candidate_leaf,
                    O_RDWR | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | O_NOCTTY, 0600);
                if (c->candidate < 0) { error = import_errno(); if (error == EEXIST) *disposition = 3; }
                else {
                    *disposition = 2; struct stat file;
                    if (fstat(c->candidate, &file) != 0) error = import_errno();
                    else {
                        c->identity.device = (uint64_t)file.st_dev; c->identity.inode = (uint64_t)file.st_ino; c->identity.owner = (uint64_t)geteuid();
                        error = tapal_owned_capture_verify_v1(c->candidate, c->candidate_parent, c->candidate_leaf, &c->identity, 0);
                    }
                }
            }
        }
    }
    *retirement = c->retirement_error; return error;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_write_v1(void *opaque, int64_t expected, const uint8_t *bytes, int32_t count) {
    if (opaque == NULL) return EINVAL; TapalSoundImportContext *c = import_context(opaque);
    if (c->close_attempted || c->retirement_error != 0) return EBUSY;
    return tapal_owned_capture_write_v1(c->candidate, c->candidate_parent, c->candidate_leaf, &c->identity, expected, bytes, count);
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_verify_candidate_v1(void *opaque, int64_t length) {
    if (opaque == NULL) return EINVAL; TapalSoundImportContext *c = import_context(opaque);
    if (c->close_attempted || c->retirement_error != 0) return EBUSY;
    return tapal_owned_capture_verify_v1(c->candidate, c->candidate_parent, c->candidate_leaf, &c->identity, length);
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_read_candidate_v1(void *opaque, int64_t length, int64_t offset, uint8_t *bytes, int32_t count) {
    if (opaque == NULL) return EINVAL; TapalSoundImportContext *c = import_context(opaque);
    if (c->close_attempted || c->retirement_error != 0) return EBUSY;
    return tapal_owned_capture_read_v1(c->candidate, c->candidate_parent, c->candidate_leaf, &c->identity, length, offset, bytes, count);
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_flush_v1(void *opaque, int64_t length) {
    if (opaque == NULL) return EINVAL; TapalSoundImportContext *c = import_context(opaque);
    if (c->close_attempted || c->retirement_error != 0) return EBUSY;
    return tapal_owned_capture_flush_v1(c->candidate, c->candidate_parent, c->candidate_leaf, &c->identity, length);
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_close_v1(void *opaque) {
    if (opaque == NULL) return EINVAL; TapalSoundImportContext *c = import_context(opaque);
    if (c->close_attempted) return c->close_error; c->close_attempted = 1;
    // A failed helper still depends on this context/descriptors; never free lower owners on its B.
    if (c->retirement_error != 0) return c->close_error = c->retirement_error;
    int first = 0, error;
    for (int i = 0; i < 3; ++i) {
        struct sound_import_file *r = &c->reads[i]; error = import_close_fd(&r->fd, &r->close_attempted, &r->close_error);
        if (first == 0) first = error;
    }
    error = import_close_fd(&c->candidate, &c->candidate_attempted, &c->candidate_error); if (first == 0) first = error;
    if (first == 0) { error = import_close_fd(&c->candidate_parent, &c->parent_attempted, &c->parent_error); if (first == 0) first = error; }
    if (first == 0 && (c->directory != NULL || c->duplicate >= 0)) first = import_close_directory(c);
    if (first == 0 && c->acl != NULL) first = EBUSY; // No retry after failed or interrupted helper factory/retirement.
    if (first == 0) first = import_close_fd(&c->sounds, &c->sounds_attempted, &c->sounds_error);
    if (first == 0) first = import_close_fd(&c->library, &c->library_attempted, &c->library_error);
    c->close_error = first; if (first != 0 && c->retirement_error == 0) c->retirement_error = first;
    return first;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_import_destroy_v1(void *opaque) {
    if (opaque == NULL) return EINVAL; TapalSoundImportContext *c = import_context(opaque);
    if (!c->close_attempted || c->close_error != 0 || c->retirement_error != 0 || c->library >= 0 || c->sounds >= 0 ||
        c->candidate >= 0 || c->candidate_parent >= 0 || c->duplicate >= 0 || c->directory != NULL || c->acl != NULL) return EBUSY;
    for (int i = 0; i < 3; ++i) if (c->reads[i].fd >= 0) return EBUSY;
    @try { (void)CFBridgingRelease(opaque); return 0; }
    @catch (NSException *error) { (void)error; return EIO; }
}

// The selected UI route owns its originating view, all returned URLs, input fd and
// actual dismissal. Ordinary import/export/native sound bodies above remain exact.
#import <TargetConditionals.h>
#if TARGET_OS_IOS
#import <UIKit/UIKit.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#include <stdlib.h>

typedef int32_t (*tapal_sound_selection_callback_v1)(void *, int32_t, int32_t);
struct tapal_sound_selection_context_v1 {
    void *owner_root, *initialized_owner_root;
    tapal_sound_selection_callback_v1 callback;
    void *cookie;
    int fd, fd_close_attempted, fd_close_error;
    int objc_attempted, objc_returned, initialized;
    int presenter_started, presentation_pending, presentation_finished;
    int stop_requested, dismissal_attempted, dismissal_pending, dismissal_finished;
    int callback_depth, terminal, selected, scope_attempted, scope_returned, scope_started, scope_stop_attempted, scope_stopped;
    int helper_unsettled, first_retirement, close_attempted, close_error;
};
@class TapalSelectedSoundPicker;
static int sound_selection_stop(struct tapal_sound_selection_context_v1 *c);
static void sound_selection_notify(struct tapal_sound_selection_context_v1 *c, int32_t kind, int32_t value) {
    if (c == NULL || c->callback == NULL) return;
    c->callback_depth++;
    int error = c->callback(c->cookie, kind, value);
    if (error != 0 && !c->first_retirement) c->first_retirement = error;
    c->callback_depth--;
}

static int sound_selection_callback_enter(struct tapal_sound_selection_context_v1 *c) {
    if (c == NULL || c->callback == NULL) return EBUSY;
    int error = c->callback(c->cookie, 0, 0);
    if (error != 0) { if (!c->first_retirement) c->first_retirement = error; return error; }
    c->callback_depth++; return 0;
}
static void sound_selection_callback_leave(struct tapal_sound_selection_context_v1 *c) {
    int error = c->callback(c->cookie, 4, 0);
    if (error != 0 && !c->first_retirement) c->first_retirement = error;
    c->callback_depth--;
}

@interface TapalSelectedSoundPicker : NSObject <UIDocumentPickerDelegate, UIAdaptivePresentationControllerDelegate> {
@public
    struct tapal_sound_selection_context_v1 *context;
    __strong UIView *view;
    __strong UIWindow *window;
    __strong UIViewController *presenter;
    __strong UIDocumentPickerViewController *picker;
    __strong UIDocumentPickerViewController *initialized_picker;
    __strong NSArray<UTType *> *content_types;
    __strong UIPresentationController *actual_presentation;
    __strong NSArray<NSURL *> *returned_urls;
    __strong NSArray<NSURL *> *immutable_urls;
    __strong NSURL *selected_url;
    __strong NSException *first_exception;
}
@end
@implementation TapalSelectedSoundPicker
- (void)documentPicker:(UIDocumentPickerViewController *)controller didPickDocumentsAtURLs:(NSArray<NSURL *> *)urls {
    struct tapal_sound_selection_context_v1 *c = context;
    if (c == NULL) return;
    if (sound_selection_callback_enter(c) != 0) return;
    @try {
        if (controller != picker || c->terminal) return;
        returned_urls = urls; // The whole actual native collection before count/copy/conversion.
        c->helper_unsettled = 1;
        immutable_urls = [urls copy]; c->helper_unsettled = 0;
        selected_url = immutable_urls.firstObject;
        c->selected = selected_url != nil; c->terminal = 1;
        sound_selection_notify(c, 1, c->selected);
    } @catch (NSException *error) {
        first_exception = error; c->helper_unsettled = 1;
        if (c->first_retirement == 0) c->first_retirement = EIO;
        sound_selection_notify(c, 3, EIO);
    } @finally { sound_selection_callback_leave(c); }
}
- (void)documentPickerWasCancelled:(UIDocumentPickerViewController *)controller {
    struct tapal_sound_selection_context_v1 *c = context;
    if (c == NULL || controller != picker) return;
    if (sound_selection_callback_enter(c) != 0) return;
    @try { if (!c->terminal) { c->terminal = 1; c->selected = 0; sound_selection_notify(c, 1, 0); } }
    @catch (NSException *error) { first_exception = error; c->helper_unsettled = 1; if (!c->first_retirement) c->first_retirement = EIO; sound_selection_notify(c, 3, EIO); }
    @finally { sound_selection_callback_leave(c); }
}
- (void)presentationControllerDidDismiss:(UIPresentationController *)presentationController {
    struct tapal_sound_selection_context_v1 *c = context;
    if (c == NULL) return;
    if (sound_selection_callback_enter(c) != 0) return;
    @try {
        if (!c->terminal) { c->terminal = 1; sound_selection_notify(c, 1, 0); }
        // UIKit's actual adaptive dismissal callback is an actual dismissal edge.
        c->dismissal_finished = 1; c->dismissal_pending = 0; sound_selection_notify(c, 2, 0);
    } @catch (NSException *error) { first_exception = error; c->helper_unsettled = 1; if (!c->first_retirement) c->first_retirement = EIO; }
    @finally { sound_selection_callback_leave(c); }
}
@end
static TapalSelectedSoundPicker *sound_selection_owner(struct tapal_sound_selection_context_v1 *c) {
    return c == NULL ? nil : (__bridge TapalSelectedSoundPicker *)c->owner_root;
}
static int sound_selection_current(TapalSelectedSoundPicker *owner) {
    return owner != nil && owner->view != nil && owner->window != nil && owner->presenter != nil &&
        owner->view.window == owner->window && owner->window.rootViewController == owner->presenter;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_create_v1(void **out_context) {
    if (out_context == NULL || *out_context != NULL) return EINVAL;
    struct tapal_sound_selection_context_v1 *c = calloc(1, sizeof(*c));
    if (c == NULL) return ENOMEM;
    c->fd = -1; *out_context = c; // Pure C receiver, published BEFORE any Objective-C factory.
    return 0;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_present_v1(void *opaque, void *actual_view, void *actual_window,
    void *actual_presenter, tapal_sound_selection_callback_v1 callback, void *cookie) {
    struct tapal_sound_selection_context_v1 *c = opaque;
    if (c == NULL || callback == NULL || cookie == NULL || actual_view == NULL || actual_window == NULL || actual_presenter == NULL ||
        ![NSThread isMainThread] || c->objc_attempted || c->close_attempted || c->stop_requested) return EINVAL;
    c->callback = callback; c->cookie = cookie;
    @try {
        c->objc_attempted = 1; c->helper_unsettled = 1;
        TapalSelectedSoundPicker *owner = [TapalSelectedSoundPicker alloc];
        c->owner_root = (__bridge_retained void *)owner; c->objc_returned = owner != nil;
        if (!c->objc_returned) return ENOMEM;
        TapalSelectedSoundPicker *initialized = [owner init];
        c->initialized_owner_root = (__bridge_retained void *)initialized;
        if (initialized != owner) return ENOTSUP; // Exact alloc/init root retained on unsupported factory replacement.
        c->initialized = 1; c->helper_unsettled = 0; owner->context = c;
        owner->view = (__bridge UIView *)actual_view; owner->window = (__bridge UIWindow *)actual_window;
        owner->presenter = (__bridge UIViewController *)actual_presenter;
        if (!sound_selection_current(owner) || owner->presenter.presentedViewController != nil) return ESTALE;
        c->helper_unsettled = 1;
        owner->picker = [UIDocumentPickerViewController alloc];
        if (owner->picker == nil) return ENOMEM;
        owner->content_types = @[UTTypeWAV];
        owner->initialized_picker = [owner->picker initForOpeningContentTypes:owner->content_types asCopy:NO];
        if (owner->initialized_picker != owner->picker) return ENOTSUP;
        owner->picker.allowsMultipleSelection = NO; owner->picker.delegate = owner;
        owner->actual_presentation = owner->picker.presentationController;
        owner->actual_presentation.delegate = owner;
        c->helper_unsettled = 0;
        c->presenter_started = 1; c->presentation_pending = 1; c->helper_unsettled = 1;
        [owner->presenter presentViewController:owner->picker animated:YES completion:^{
            struct tapal_sound_selection_context_v1 *actual = owner->context;
            if (actual == NULL) return;
            if (sound_selection_callback_enter(actual) != 0) return;
            @try {
                actual->presentation_pending = 0; actual->presentation_finished = 1;
                if (actual->stop_requested) {
                    int error = sound_selection_stop(actual);
                    if (error != 0) sound_selection_notify(actual, 3, error);
                }
            } @catch (NSException *error) { owner->first_exception = error; actual->helper_unsettled = 1; if (!actual->first_retirement) actual->first_retirement = EIO; sound_selection_notify(actual, 3, EIO); }
            @finally { sound_selection_callback_leave(actual); }
        }];
        c->helper_unsettled = 0; return 0;
    } @catch (NSException *error) {
        TapalSelectedSoundPicker *owner = sound_selection_owner(c); if (owner != nil) owner->first_exception = error;
        c->helper_unsettled = 1; if (!c->first_retirement) c->first_retirement = EIO; return EIO;
    }
}
static int sound_selection_stop(struct tapal_sound_selection_context_v1 *c) {
    if (c == NULL || ![NSThread isMainThread]) return EINVAL;
    c->stop_requested = 1;
    if (c->first_retirement || c->helper_unsettled) return c->first_retirement ? c->first_retirement : EBUSY;
    if (c->dismissal_finished) { sound_selection_notify(c, 2, 0); return 0; }
    if (c->presentation_pending) return 0; // Actual presentation callback starts dismissal, never a task-status guess.
    if (!c->presenter_started) { c->dismissal_finished = 1; sound_selection_notify(c, 2, 0); return 0; }
    if (c->dismissal_attempted) return c->first_retirement;
    TapalSelectedSoundPicker *owner = sound_selection_owner(c); if (owner == nil) return EBUSY;
    @try {
        c->dismissal_attempted = 1; c->dismissal_pending = 1; c->helper_unsettled = 1;
        [owner->picker dismissViewControllerAnimated:NO completion:^{
            struct tapal_sound_selection_context_v1 *actual = owner->context; if (actual == NULL) return;
            if (sound_selection_callback_enter(actual) != 0) return;
            @try {
                actual->dismissal_pending = 0; actual->dismissal_finished = 1;
                if (!actual->terminal) { actual->terminal = 1; actual->selected = 0; sound_selection_notify(actual, 1, 0); }
                sound_selection_notify(actual, 2, 0);
            } @catch (NSException *error) { owner->first_exception = error; actual->helper_unsettled = 1; if (!actual->first_retirement) actual->first_retirement = EIO; }
            @finally { sound_selection_callback_leave(actual); }
        }];
        c->helper_unsettled = 0; return 0;
    } @catch (NSException *error) { owner->first_exception = error; c->helper_unsettled = 1; if (!c->first_retirement) c->first_retirement = EIO; return EIO; }
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_stop_v1(void *opaque, int32_t *actual_dismissal) {
    struct tapal_sound_selection_context_v1 *c = opaque;
    if (actual_dismissal == NULL) return EINVAL;
    *actual_dismissal = 0; int error = sound_selection_stop(c);
    if (c != NULL) *actual_dismissal = c->dismissal_finished;
    return error;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_open_v1(void *opaque) {
    struct tapal_sound_selection_context_v1 *c = opaque; TapalSelectedSoundPicker *owner = sound_selection_owner(c);
    if (c == NULL || owner == nil || ![NSThread isMainThread] || c->stop_requested || c->scope_attempted ||
        !c->terminal || !c->selected || c->fd >= 0 || !sound_selection_current(owner)) return EINVAL;
    @try {
        if (owner->selected_url == nil || !owner->selected_url.isFileURL) return EINVAL;
        c->scope_attempted = 1; c->helper_unsettled = 1;
        c->scope_started = [owner->selected_url startAccessingSecurityScopedResource];
        c->scope_returned = 1; c->helper_unsettled = 0;
        // A false start is legitimate for already-accessible local files, matching ordinary Avalonia.
        c->helper_unsettled = 1; const char *path = owner->selected_url.fileSystemRepresentation;
        if (path == NULL) { c->helper_unsettled = 0; return EINVAL; }
        errno = 0; c->fd = open(path, O_RDONLY | O_CLOEXEC | O_NONBLOCK); int error = c->fd < 0 ? errno : 0;
        c->helper_unsettled = 0; if (error != 0) return error;
        struct stat status; if (fstat(c->fd, &status) != 0) return errno;
        if (!S_ISREG(status.st_mode)) return ENOTSUP;
        return 0;
    } @catch (NSException *error) { owner->first_exception = error; c->helper_unsettled = 1; if (!c->first_retirement) c->first_retirement = EIO; return EIO; }
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_read_v1(void *opaque, void *bytes, int32_t count, int32_t *actual) {
    struct tapal_sound_selection_context_v1 *c = opaque;
    if (c == NULL || c->fd < 0 || bytes == NULL || actual == NULL || count < 0 || count > 65536 || c->fd_close_attempted) return EINVAL;
    *actual = 0; ssize_t read_count;
    do { read_count = read(c->fd, bytes, (size_t)count); } while (read_count < 0 && errno == EINTR);
    if (read_count < 0) return errno;
    if (read_count > INT32_MAX) return EIO;
    *actual = (int32_t)read_count; return 0;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_close_input_v1(void *opaque) {
    struct tapal_sound_selection_context_v1 *c = opaque; TapalSelectedSoundPicker *owner = sound_selection_owner(c);
    if (c == NULL || ![NSThread isMainThread]) return EINVAL;
    if (c->fd_close_attempted) return c->fd_close_error;
    if (c->helper_unsettled || c->first_retirement || (c->scope_attempted && !c->scope_returned)) return EBUSY;
    c->fd_close_attempted = 1;
    if (c->fd >= 0) { if (close(c->fd) != 0) { c->fd_close_error = errno; if (!c->first_retirement) c->first_retirement = c->fd_close_error; return c->fd_close_error; } c->fd = -1; }
    if (c->scope_started && !c->scope_stopped) {
        c->scope_stop_attempted = 1;
        @try { [owner->selected_url stopAccessingSecurityScopedResource]; c->scope_stopped = 1; }
        @catch (NSException *error) { owner->first_exception = error; c->fd_close_error = EIO; if (!c->first_retirement) c->first_retirement = EIO; return EIO; }
    }
    return 0;
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_close_v1(void *opaque) {
    struct tapal_sound_selection_context_v1 *c = opaque; TapalSelectedSoundPicker *owner = sound_selection_owner(c);
    if (c == NULL || ![NSThread isMainThread]) return EINVAL;
    if (c->close_attempted) return c->close_error;
    c->close_attempted = 1;
    if (c->helper_unsettled || c->first_retirement || c->callback_depth != 0 || c->presentation_pending || c->dismissal_pending ||
        (c->presenter_started && !c->dismissal_finished) || c->fd >= 0 ||
        (c->scope_started && !c->scope_stopped) || (c->objc_attempted && (!c->objc_returned || !c->initialized))) return c->close_error = EBUSY;
    @try {
        if (owner != nil) {
            owner->picker.delegate = nil; owner->actual_presentation.delegate = nil;
            owner->context = NULL; // Any later retained delegate sees no context before native receiver free.
            // All actual URLs/controller/inputs stay strongly held until the one cached owner release.
        }
        return 0;
    } @catch (NSException *error) { if (owner != nil) owner->first_exception = error; c->first_retirement = EIO; return c->close_error = EIO; }
}
TAPAL_SOUND_EXPORT int32_t tapal_sound_selection_destroy_v1(void *opaque) {
    struct tapal_sound_selection_context_v1 *c = opaque;
    if (c == NULL || ![NSThread isMainThread] || !c->close_attempted || c->close_error || c->first_retirement || c->callback_depth) return EBUSY;
    @try {
        if (c->initialized_owner_root != NULL) { (void)CFBridgingRelease(c->initialized_owner_root); c->initialized_owner_root = NULL; }
        if (c->owner_root != NULL) { (void)CFBridgingRelease(c->owner_root); c->owner_root = NULL; }
        c->callback = NULL; c->cookie = NULL; free(c); return 0;
    } @catch (NSException *error) { (void)error; c->first_retirement = EIO; return EIO; }
}
#endif
