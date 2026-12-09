/*
 * ExtDrive native layer: a flat C API over lwext4 for P/Invoke.
 *
 * The block device is supplied by the caller as read/write/flush callbacks with byte offsets,
 * so the managed side decides where the bytes live (image file, \\.\PhysicalDriveN window...).
 * Every path is relative to the volume root ("/", "/etc/fstab"). lwext4 keeps global state and
 * is not thread safe: the caller serialises all calls.
 *
 * Error codes are lwext4's own errno values (Linux numbering, CONFIG_HAVE_OWN_ERRNO=1).
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#ifndef EXTDRIVE_H
#define EXTDRIVE_H

#include <stdint.h>

#ifdef _WIN32
#define XD_API __declspec(dllexport)
#else
#define XD_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define XD_ABI_VERSION 1

typedef int (*xd_io_fn)(void *ctx, uint64_t offset, void *buf, uint32_t len);
typedef int (*xd_flush_fn)(void *ctx);

typedef struct xd_volume xd_volume;
typedef struct xd_file xd_file;
typedef struct xd_dir xd_dir;

/* All fields 64-bit or fixed arrays: identical layout for every compiler. */
typedef struct xd_fsinfo {
	uint64_t block_size;
	uint64_t blocks_count;
	uint64_t free_blocks;
	uint64_t inodes_count;
	uint64_t free_inodes;
	uint64_t feature_compat;
	uint64_t feature_incompat;
	uint64_t feature_ro_compat;
	uint64_t read_only;      /* 1: mounted read-only (requested or forced by features) */
	uint64_t journal_active; /* 1: writes go through the jbd2 journal */
	char volume_name[24];
} xd_fsinfo;

typedef struct xd_stat {
	uint64_t ino;
	uint64_t mode;     /* st_mode: type bits | permissions */
	uint64_t uid;
	uint64_t gid;
	uint64_t size;
	uint64_t links;
	int64_t atime;
	int64_t mtime;
	int64_t ctime;
	int64_t crtime;
	uint64_t dev;      /* rdev of device nodes */
	uint64_t flags;    /* inode flags (EXT4_INODE_FLAG_*) */
} xd_stat;

XD_API int xd_abi_version(void);

/* Mounts the filesystem found at offset 0 of the device. sector_size must be a power of two
 * between 512 and 4096; size is rounded down to whole sectors. When read_only is 0 but the
 * filesystem has read-only features lwext4 does not support, the volume mounts read-only and
 * xd_fsinfo.read_only says so. */
XD_API int xd_mount(uint64_t size, uint32_t sector_size, xd_io_fn read, xd_io_fn write,
		    xd_flush_fn flush, void *ctx, int read_only, xd_volume **out);

/* Flushes everything, stops the journal, unmounts and frees the volume. */
XD_API int xd_umount(xd_volume *v);

/* 1 if the superblock has the needs_recovery flag (journal holds unreplayed transactions). */
XD_API int xd_needs_recovery(xd_volume *v);
/* Replays the journal (ext4_recover). Requires a writable mount. */
XD_API int xd_recover(xd_volume *v);
/* Starts journaled writes (only for writable mounts of filesystems with a journal). */
XD_API int xd_journal_start(xd_volume *v);
/* Writes cached blocks to the device and calls the flush callback. */
XD_API int xd_flush(xd_volume *v);

XD_API int xd_info(xd_volume *v, xd_fsinfo *info);

XD_API int xd_stat_path(xd_volume *v, const char *path, xd_stat *st);
XD_API int xd_lstat_exists(xd_volume *v, const char *path);

XD_API int xd_dir_open(xd_volume *v, const char *path, xd_dir **out);
/* Returns 1 and fills name/ino/type for the next entry, 0 at the end, negative errno on error.
 * type: 0 unknown, 1 file, 2 dir, 3 chr, 4 blk, 5 fifo, 6 sock, 7 symlink. */
XD_API int xd_dir_next(xd_dir *d, char *name, uint32_t name_cap, uint32_t *ino, uint32_t *type);
XD_API void xd_dir_close(xd_dir *d);

/* flags: lwext4 O_* (Linux values): O_RDONLY 0, O_WRONLY 1, O_RDWR 2, O_CREAT 0100,
 * O_EXCL 0200, O_TRUNC 01000, O_APPEND 02000. */
XD_API int xd_open(xd_volume *v, const char *path, int flags, xd_file **out);
XD_API int xd_pread(xd_file *f, uint64_t offset, void *buf, uint32_t len, uint32_t *done);
XD_API int xd_pwrite(xd_file *f, uint64_t offset, const void *buf, uint32_t len, uint32_t *done);
XD_API int xd_fsize(xd_file *f, uint64_t *size);
XD_API int xd_ftruncate(xd_file *f, uint64_t size);
XD_API int xd_close(xd_file *f);

XD_API int xd_mkdir(xd_volume *v, const char *path);
/* Removes a directory with everything inside it. */
XD_API int xd_rmdir_recursive(xd_volume *v, const char *path);
XD_API int xd_unlink(xd_volume *v, const char *path);
XD_API int xd_rename(xd_volume *v, const char *from, const char *to);
XD_API int xd_link(xd_volume *v, const char *existing, const char *link_path);
XD_API int xd_symlink(xd_volume *v, const char *target, const char *path);
XD_API int xd_readlink(xd_volume *v, const char *path, char *buf, uint32_t cap, uint32_t *len);
XD_API int xd_mknod(xd_volume *v, const char *path, uint32_t type, uint32_t dev);
XD_API int xd_chmod(xd_volume *v, const char *path, uint32_t mode);
XD_API int xd_chown(xd_volume *v, const char *path, uint32_t uid, uint32_t gid);
XD_API int xd_set_times(xd_volume *v, const char *path, int64_t atime, int64_t mtime, int64_t ctime);

#ifdef __cplusplus
}
#endif

#endif
