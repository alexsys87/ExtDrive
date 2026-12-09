/*
 * ExtDrive native layer over lwext4. See extdrive.h.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "extdrive.h"

#include <ext4.h>
#include <ext4_blockdev.h>
#include <ext4_errno.h>
#include <ext4_inode.h>
#include <ext4_oflags.h>
#include <ext4_super.h>
#include <ext4_types.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define XD_MAX_VOLUMES CONFIG_EXT4_MOUNTPOINTS_COUNT
#define XD_PATH_MAX 4200

#ifndef ENAMETOOLONG
#define ENAMETOOLONG 36
#endif
#ifndef EBUSY
#define EBUSY 16
#endif

struct xd_volume {
	struct ext4_blockdev bd; /* first member: bread/bwrite get this pointer */
	struct ext4_blockdev_iface iface;
	xd_io_fn read;
	xd_io_fn write;
	xd_flush_fn flush;
	void *ctx;
	int slot;
	int read_only;
	int journal;
	char dev_name[16];
	char mp[16];
};

struct xd_file {
	ext4_file f;
	xd_volume *v;
};

struct xd_dir {
	ext4_dir d;
	xd_volume *v;
};

static xd_volume *g_slots[XD_MAX_VOLUMES];

static xd_volume *vol_of(struct ext4_blockdev *bdev)
{
	return (xd_volume *)bdev;
}

static int bd_open(struct ext4_blockdev *bdev)
{
	(void)bdev;
	return EOK;
}

static int bd_close(struct ext4_blockdev *bdev)
{
	(void)bdev;
	return EOK;
}

static int bd_bread(struct ext4_blockdev *bdev, void *buf, uint64_t blk_id, uint32_t blk_cnt)
{
	xd_volume *v = vol_of(bdev);
	uint64_t bs = bdev->bdif->ph_bsize;
	uint64_t len = (uint64_t)blk_cnt * bs;
	if (!blk_cnt)
		return EOK;
	if (blk_id + blk_cnt > bdev->bdif->ph_bcnt || len > 0xFFFFFFFFu)
		return EINVAL;
	return v->read(v->ctx, blk_id * bs, buf, (uint32_t)len) ? EIO : EOK;
}

static int bd_bwrite(struct ext4_blockdev *bdev, const void *buf, uint64_t blk_id, uint32_t blk_cnt)
{
	xd_volume *v = vol_of(bdev);
	uint64_t bs = bdev->bdif->ph_bsize;
	uint64_t len = (uint64_t)blk_cnt * bs;
	if (v->read_only)
		return EROFS;
	if (!blk_cnt)
		return EOK;
	if (blk_id + blk_cnt > bdev->bdif->ph_bcnt || len > 0xFFFFFFFFu)
		return EINVAL;
	return v->write(v->ctx, blk_id * bs, (void *)buf, (uint32_t)len) ? EIO : EOK;
}

static int full_path(xd_volume *v, const char *path, char *out)
{
	size_t ml = strlen(v->mp);
	size_t pl;
	if (!path)
		return EINVAL;
	while (*path == '/')
		path++;
	pl = strlen(path);
	if (ml + pl + 1 > XD_PATH_MAX)
		return ENAMETOOLONG;
	memcpy(out, v->mp, ml);
	memcpy(out + ml, path, pl + 1);
	/* lwext4 does not accept a trailing slash on non-root paths */
	while (pl > 0 && out[ml + pl - 1] == '/') {
		out[ml + pl - 1] = 0;
		pl--;
	}
	return EOK;
}

#define WITH_PATH(v, path, buf)                                                \
	char buf[XD_PATH_MAX];                                                 \
	do {                                                                   \
		int _r;                                                        \
		if (!(v))                                                      \
			return EINVAL;                                         \
		_r = full_path((v), (path), buf);                              \
		if (_r != EOK)                                                 \
			return _r;                                             \
	} while (0)

static int path_exists(const char *full)
{
	struct ext4_inode inode;
	uint32_t ino;
	return ext4_raw_inode_fill(full, &ino, &inode) == EOK;
}

#define REQUIRE_RW(v)                                                          \
	do {                                                                   \
		if ((v)->read_only)                                            \
			return EROFS;                                          \
	} while (0)

XD_API int xd_abi_version(void)
{
	return XD_ABI_VERSION;
}

XD_API int xd_mount(uint64_t size, uint32_t sector_size, xd_io_fn read, xd_io_fn write,
		    xd_flush_fn flush, void *ctx, int read_only, xd_volume **out)
{
	xd_volume *v;
	int slot, r;
	struct ext4_sblock *sb = NULL;

	if (!out || !read || (!read_only && !write))
		return EINVAL;
	*out = NULL;
	if (sector_size < 512 || sector_size > 4096 || (sector_size & (sector_size - 1)))
		return EINVAL;
	if (size / sector_size < 2)
		return EINVAL;

	for (slot = 0; slot < XD_MAX_VOLUMES; slot++)
		if (!g_slots[slot])
			break;
	if (slot == XD_MAX_VOLUMES)
		return EBUSY;

	v = (xd_volume *)calloc(1, sizeof(*v));
	if (!v)
		return ENOMEM;
	v->iface.ph_bbuf = (uint8_t *)calloc(1, sector_size);
	if (!v->iface.ph_bbuf) {
		free(v);
		return ENOMEM;
	}
	v->iface.open = bd_open;
	v->iface.close = bd_close;
	v->iface.bread = bd_bread;
	v->iface.bwrite = bd_bwrite;
	v->iface.ph_bsize = sector_size;
	v->iface.ph_bcnt = size / sector_size;
	v->bd.bdif = &v->iface;
	v->bd.part_offset = 0;
	v->bd.part_size = v->iface.ph_bcnt * sector_size;
	v->read = read;
	v->write = write;
	v->flush = flush;
	v->ctx = ctx;
	v->slot = slot;
	v->read_only = read_only ? 1 : 0;
	snprintf(v->dev_name, sizeof(v->dev_name), "xd%d", slot);
	snprintf(v->mp, sizeof(v->mp), "/xd%d/", slot);

	r = ext4_device_register(&v->bd, v->dev_name);
	if (r != EOK)
		goto fail_free;

	r = ext4_mount(v->dev_name, v->mp, v->read_only != 0);
	if (r != EOK)
		goto fail_unreg;

	/* lwext4 forces read-only when the filesystem has ro_compat features it cannot write */
	if (ext4_get_sblock(v->mp, &sb) == EOK && sb && !v->read_only) {
		uint32_t ro = ext4_get32(sb, features_read_only);
		if (ro & ~CONFIG_SUPPORTED_FRO_COM)
			v->read_only = 1;
	}

	g_slots[slot] = v;
	*out = v;
	return EOK;

fail_unreg:
	ext4_device_unregister(v->dev_name);
fail_free:
	free(v->iface.ph_bbuf);
	free(v);
	return r;
}

XD_API int xd_umount(xd_volume *v)
{
	int r, r2;
	if (!v)
		return EINVAL;
	r = EOK;
	if (!v->read_only) {
		r = ext4_cache_write_back(v->mp, false);
		if (v->journal) {
			r2 = ext4_journal_stop(v->mp);
			if (r == EOK)
				r = r2;
			v->journal = 0;
		}
	}
	r2 = ext4_umount(v->mp);
	if (r == EOK)
		r = r2;
	if (!v->read_only && v->flush)
		v->flush(v->ctx);
	ext4_device_unregister(v->dev_name);
	g_slots[v->slot] = NULL;
	free(v->iface.ph_bbuf);
	free(v);
	return r;
}

XD_API int xd_needs_recovery(xd_volume *v)
{
	struct ext4_sblock *sb = NULL;
	if (!v || ext4_get_sblock(v->mp, &sb) != EOK || !sb)
		return 0;
	return ext4_sb_feature_incom(sb, EXT4_FINCOM_RECOVER) ? 1 : 0;
}

XD_API int xd_recover(xd_volume *v)
{
	int r;
	if (!v)
		return EINVAL;
	REQUIRE_RW(v);
	if (!xd_needs_recovery(v))
		return EOK;
	r = ext4_recover(v->mp);
	if (r == EOK && v->flush)
		v->flush(v->ctx);
	return r;
}

XD_API int xd_journal_start(xd_volume *v)
{
	struct ext4_sblock *sb = NULL;
	int r;
	if (!v)
		return EINVAL;
	REQUIRE_RW(v);
	if (v->journal)
		return EOK;
	if (ext4_get_sblock(v->mp, &sb) != EOK || !sb)
		return EIO;
	if (!ext4_sb_feature_com(sb, EXT4_FCOM_HAS_JOURNAL))
		return EOK;
	r = ext4_journal_start(v->mp);
	if (r == EOK)
		v->journal = 1;
	return r;
}

XD_API int xd_flush(xd_volume *v)
{
	int r;
	if (!v)
		return EINVAL;
	if (v->read_only)
		return EOK;
	r = ext4_cache_flush(v->mp);
	if (v->flush) {
		int r2 = v->flush(v->ctx) ? EIO : EOK;
		if (r == EOK)
			r = r2;
	}
	return r;
}

XD_API int xd_info(xd_volume *v, xd_fsinfo *info)
{
	struct ext4_mount_stats st;
	struct ext4_sblock *sb = NULL;
	int r;
	if (!v || !info)
		return EINVAL;
	memset(info, 0, sizeof(*info));
	r = ext4_mount_point_stats(v->mp, &st);
	if (r != EOK)
		return r;
	info->block_size = st.block_size;
	info->blocks_count = st.blocks_count;
	info->free_blocks = st.free_blocks_count;
	info->inodes_count = st.inodes_count;
	info->free_inodes = st.free_inodes_count;
	memcpy(info->volume_name, st.volume_name, sizeof(st.volume_name));
	if (ext4_get_sblock(v->mp, &sb) == EOK && sb) {
		info->feature_compat = ext4_get32(sb, features_compatible);
		info->feature_incompat = ext4_get32(sb, features_incompatible);
		info->feature_ro_compat = ext4_get32(sb, features_read_only);
	}
	info->read_only = (uint64_t)v->read_only;
	info->journal_active = (uint64_t)v->journal;
	return EOK;
}

XD_API int xd_stat_path(xd_volume *v, const char *path, xd_stat *st)
{
	struct ext4_inode inode;
	struct ext4_sblock *sb = NULL;
	uint32_t ino = 0;
	int r;
	WITH_PATH(v, path, p);
	if (!st)
		return EINVAL;
	r = ext4_get_sblock(v->mp, &sb);
	if (r != EOK)
		return r;
	r = ext4_raw_inode_fill(p, &ino, &inode);
	if (r != EOK)
		return r;
	memset(st, 0, sizeof(*st));
	st->ino = ino;
	st->mode = ext4_inode_get_mode(sb, &inode);
	st->uid = ext4_inode_get_uid(&inode);
	st->gid = ext4_inode_get_gid(&inode);
	st->size = ext4_inode_get_size(sb, &inode);
	st->links = ext4_inode_get_links_cnt(&inode);
	st->atime = ext4_inode_get_access_time(&inode);
	st->mtime = ext4_inode_get_modif_time(&inode);
	st->ctime = ext4_inode_get_change_inode_time(&inode);
	st->crtime = ext4_inode_get_crtime(&inode);
	st->dev = ext4_inode_get_dev(&inode);
	st->flags = ext4_inode_get_flags(&inode);
	return EOK;
}

XD_API int xd_lstat_exists(xd_volume *v, const char *path)
{
	struct ext4_inode inode;
	uint32_t ino;
	char p[XD_PATH_MAX];
	if (!v || full_path(v, path, p) != EOK)
		return 0;
	return ext4_raw_inode_fill(p, &ino, &inode) == EOK ? 1 : 0;
}

XD_API int xd_dir_open(xd_volume *v, const char *path, xd_dir **out)
{
	xd_dir *d;
	int r;
	WITH_PATH(v, path, p);
	if (!out)
		return EINVAL;
	*out = NULL;
	d = (xd_dir *)calloc(1, sizeof(*d));
	if (!d)
		return ENOMEM;
	r = ext4_dir_open(&d->d, p);
	if (r != EOK) {
		free(d);
		return r;
	}
	d->v = v;
	*out = d;
	return EOK;
}

XD_API int xd_dir_next(xd_dir *d, char *name, uint32_t name_cap, uint32_t *ino, uint32_t *type)
{
	const ext4_direntry *e;
	uint32_t n;
	if (!d || !name || name_cap < 256)
		return -EINVAL;
	for (;;) {
		e = ext4_dir_entry_next(&d->d);
		if (!e)
			return 0;
		if (e->inode == 0)
			continue;
		break;
	}
	n = e->name_length;
	memcpy(name, e->name, n);
	name[n] = 0;
	if (ino)
		*ino = e->inode;
	if (type)
		*type = e->inode_type;
	return 1;
}

XD_API void xd_dir_close(xd_dir *d)
{
	if (!d)
		return;
	ext4_dir_close(&d->d);
	free(d);
}

XD_API int xd_open(xd_volume *v, const char *path, int flags, xd_file **out)
{
	xd_file *f;
	int r;
	WITH_PATH(v, path, p);
	if (!out)
		return EINVAL;
	*out = NULL;
	if ((flags & (O_WRONLY | O_RDWR | O_CREAT | O_TRUNC | O_APPEND)) && v->read_only)
		return EROFS;
	if ((flags & O_CREAT) && (flags & O_EXCL) && path_exists(p))
		return EEXIST;
	f = (xd_file *)calloc(1, sizeof(*f));
	if (!f)
		return ENOMEM;
	r = ext4_fopen2(&f->f, p, flags & ~O_EXCL);
	if (r != EOK) {
		free(f);
		return r;
	}
	f->v = v;
	*out = f;
	return EOK;
}

XD_API int xd_pread(xd_file *f, uint64_t offset, void *buf, uint32_t len, uint32_t *done)
{
	size_t rc = 0;
	int r;
	if (done)
		*done = 0;
	if (!f)
		return EINVAL;
	if (offset >= ext4_fsize(&f->f))
		return EOK;
	r = ext4_fseek(&f->f, (int64_t)offset, SEEK_SET);
	if (r != EOK)
		return r;
	r = ext4_fread(&f->f, buf, len, &rc);
	if (done)
		*done = (uint32_t)rc;
	return r;
}

XD_API int xd_pwrite(xd_file *f, uint64_t offset, const void *buf, uint32_t len, uint32_t *done)
{
	size_t wc = 0;
	int r;
	uint64_t size;
	if (done)
		*done = 0;
	if (!f)
		return EINVAL;
	if (f->v->read_only)
		return EROFS;
	size = ext4_fsize(&f->f);
	if (offset > size) {
		/* lwext4 cannot seek past the end: grow the file first (holes read as zeros) */
		r = ext4_fseek(&f->f, 0, SEEK_END);
		if (r != EOK)
			return r;
		while (size < offset) {
			static const uint8_t zeros[65536];
			uint64_t chunk = offset - size;
			if (chunk > sizeof(zeros))
				chunk = sizeof(zeros);
			r = ext4_fwrite(&f->f, zeros, (size_t)chunk, &wc);
			if (r != EOK)
				return r;
			size += wc;
		}
	}
	r = ext4_fseek(&f->f, (int64_t)offset, SEEK_SET);
	if (r != EOK)
		return r;
	r = ext4_fwrite(&f->f, buf, len, &wc);
	if (done)
		*done = (uint32_t)wc;
	return r;
}

XD_API int xd_fsize(xd_file *f, uint64_t *size)
{
	if (!f || !size)
		return EINVAL;
	*size = ext4_fsize(&f->f);
	return EOK;
}

XD_API int xd_ftruncate(xd_file *f, uint64_t size)
{
	uint64_t cur;
	if (!f)
		return EINVAL;
	if (f->v->read_only)
		return EROFS;
	cur = ext4_fsize(&f->f);
	if (size == cur)
		return EOK;
	if (size > cur) {
		/* extend with zeros */
		uint32_t done;
		uint8_t z = 0;
		return xd_pwrite(f, size - 1, &z, 1, &done);
	}
	return ext4_ftruncate(&f->f, size);
}

XD_API int xd_close(xd_file *f)
{
	int r;
	if (!f)
		return EINVAL;
	r = ext4_fclose(&f->f);
	free(f);
	return r;
}

XD_API int xd_mkdir(xd_volume *v, const char *path)
{
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	if (path_exists(p))
		return EEXIST;
	return ext4_dir_mk(p);
}

XD_API int xd_rmdir_recursive(xd_volume *v, const char *path)
{
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	if (!strcmp(p, v->mp))
		return EINVAL;
	return ext4_dir_rm(p);
}

XD_API int xd_unlink(xd_volume *v, const char *path)
{
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	return ext4_fremove(p);
}

XD_API int xd_rename(xd_volume *v, const char *from, const char *to)
{
	char q[XD_PATH_MAX];
	int r;
	WITH_PATH(v, from, p);
	REQUIRE_RW(v);
	r = full_path(v, to, q);
	if (r != EOK)
		return r;
	if (path_exists(q))
		return EEXIST;
	return ext4_frename(p, q);
}

XD_API int xd_link(xd_volume *v, const char *existing, const char *link_path)
{
	char q[XD_PATH_MAX];
	int r;
	WITH_PATH(v, existing, p);
	REQUIRE_RW(v);
	r = full_path(v, link_path, q);
	if (r != EOK)
		return r;
	if (path_exists(q))
		return EEXIST;
	return ext4_flink(p, q);
}

XD_API int xd_symlink(xd_volume *v, const char *target, const char *path)
{
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	if (!target || !*target)
		return EINVAL;
	if (path_exists(p))
		return EEXIST;
	return ext4_fsymlink(target, p);
}

XD_API int xd_readlink(xd_volume *v, const char *path, char *buf, uint32_t cap, uint32_t *len)
{
	size_t rc = 0;
	int r;
	WITH_PATH(v, path, p);
	if (!buf || !cap)
		return EINVAL;
	r = ext4_readlink(p, buf, cap, &rc);
	if (len)
		*len = (uint32_t)rc;
	return r;
}

XD_API int xd_mknod(xd_volume *v, const char *path, uint32_t type, uint32_t dev)
{
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	if (path_exists(p))
		return EEXIST;
	return ext4_mknod(p, (int)type, dev);
}

XD_API int xd_chmod(xd_volume *v, const char *path, uint32_t mode)
{
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	return ext4_mode_set(p, mode & 07777);
}

XD_API int xd_chown(xd_volume *v, const char *path, uint32_t uid, uint32_t gid)
{
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	return ext4_owner_set(p, uid, gid);
}

XD_API int xd_set_times(xd_volume *v, const char *path, int64_t atime, int64_t mtime, int64_t ctime)
{
	int r = EOK;
	WITH_PATH(v, path, p);
	REQUIRE_RW(v);
	if (atime >= 0 && r == EOK)
		r = ext4_atime_set(p, (uint32_t)atime);
	if (mtime >= 0 && r == EOK)
		r = ext4_mtime_set(p, (uint32_t)mtime);
	if (ctime >= 0 && r == EOK)
		r = ext4_ctime_set(p, (uint32_t)ctime);
	return r;
}
