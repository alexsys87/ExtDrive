/*
 * Randomised write test of the ExtDrive native layer.
 *
 *   xd_stress <image> <mirror-dir> <seed> <ops> [crash]
 *       mounts the image read-write (replaying the journal first if needed), performs random
 *       operations and repeats each one on <mirror-dir> on the host. Without "crash" the volume is
 *       unmounted cleanly; with "crash" the process exits right after flushing, leaving the
 *       journal active (as when a card is pulled out).
 *   xd_stress <image> recover
 *       mounts, reports and replays the journal, unmounts.
 *
 * The calling script compares <mirror-dir> with `debugfs -R "rdump / ..."` and runs e2fsck -fn.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#define _GNU_SOURCE
#include "extdrive.h"

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

static int g_fd;

static int io_read(void *ctx, uint64_t off, void *buf, uint32_t len)
{
	(void)ctx;
	return pread(g_fd, buf, len, (off_t)off) == (ssize_t)len ? 0 : 1;
}

static int io_write(void *ctx, uint64_t off, void *buf, uint32_t len)
{
	(void)ctx;
	return pwrite(g_fd, buf, len, (off_t)off) == (ssize_t)len ? 0 : 1;
}

static int io_flush(void *ctx)
{
	(void)ctx;
	return fsync(g_fd) ? 1 : 0;
}

#define CHECK(expr)                                                                         \
	do {                                                                                \
		int _r = (expr);                                                            \
		if (_r != 0) {                                                              \
			fprintf(stderr, "%s:%d: %s -> %d\n", __FILE__, __LINE__, #expr, _r); \
			exit(2);                                                            \
		}                                                                           \
	} while (0)

#define MAXP 4096
static char *dirs[MAXP];
static int ndirs;
static char *files[MAXP];
static int nfiles;
static const char *mirror;
static uint64_t rng;

static uint32_t rnd(void)
{
	rng ^= rng << 13;
	rng ^= rng >> 7;
	rng ^= rng << 17;
	return (uint32_t)(rng >> 11);
}

static char *host(const char *p)
{
	static char buf[8192];
	snprintf(buf, sizeof(buf), "%s%s", mirror, p);
	return buf;
}

static void add(char **arr, int *n, const char *p)
{
	if (*n < MAXP)
		arr[(*n)++] = strdup(p);
}

static void del_at(char **arr, int *n, int i)
{
	free(arr[i]);
	arr[i] = arr[--(*n)];
}

static int starts_with_dir(const char *p, const char *dir)
{
	size_t l = strlen(dir);
	return !strncmp(p, dir, l) && (p[l] == '/' || p[l] == 0);
}

static void drop_subtree(const char *dir)
{
	for (int i = 0; i < nfiles;)
		if (starts_with_dir(files[i], dir))
			del_at(files, &nfiles, i);
		else
			i++;
	for (int i = 0; i < ndirs;)
		if (starts_with_dir(dirs[i], dir))
			del_at(dirs, &ndirs, i);
		else
			i++;
}

static void rename_subtree(const char *from, const char *to)
{
	char buf[8192];
	size_t l = strlen(from);
	for (int i = 0; i < nfiles; i++)
		if (starts_with_dir(files[i], from)) {
			snprintf(buf, sizeof(buf), "%s%s", to, files[i] + l);
			free(files[i]);
			files[i] = strdup(buf);
		}
	for (int i = 0; i < ndirs; i++)
		if (starts_with_dir(dirs[i], from)) {
			snprintf(buf, sizeof(buf), "%s%s", to, dirs[i] + l);
			free(dirs[i]);
			dirs[i] = strdup(buf);
		}
}

static void new_name(char *out, size_t cap, const char *dir, const char *prefix)
{
	static int counter = -1;
	if (counter < 0)
		counter = (int)(rng % 1000) * 100000;
	if (!strcmp(dir, "/"))
		dir = "";
	if (rnd() % 4 == 0)
		snprintf(out, cap, "%s/%s_%d_%s", dir, prefix, counter++,
			 "длинное имя файла с пробелами и юникодом");
	else
		snprintf(out, cap, "%s/%s%d", dir, prefix, counter++);
}

static uint8_t *data;
#define DATA_MAX (24u << 20)

static void fill(uint8_t *b, size_t n)
{
	for (size_t i = 0; i < n; i++)
		b[i] = (uint8_t)rnd();
}

static void write_file(xd_volume *v, const char *p, uint32_t size)
{
	xd_file *f;
	uint32_t done, pos = 0;
	int fd;
	fill(data, size);
	CHECK(xd_open(v, p, 01 | 0100 | 01000, &f));
	while (pos < size) {
		uint32_t chunk = 1 + rnd() % (1u << 20);
		if (chunk > size - pos)
			chunk = size - pos;
		CHECK(xd_pwrite(f, pos, data + pos, chunk, &done));
		if (done != chunk) {
			fprintf(stderr, "short write\n");
			exit(2);
		}
		pos += chunk;
	}
	CHECK(xd_close(f));
	CHECK(xd_chmod(v, p, 0644));
	fd = open(host(p), O_WRONLY | O_CREAT | O_TRUNC, 0644);
	if (fd < 0 || write(fd, data, size) != (ssize_t)size) {
		perror("host write");
		exit(2);
	}
	close(fd);
}

static void verify_file(xd_volume *v, const char *p)
{
	struct stat st;
	xd_file *f;
	uint64_t size;
	uint32_t done;
	uint8_t *buf;
	int fd;
	if (stat(host(p), &st))
		return;
	CHECK(xd_open(v, p, 0, &f));
	CHECK(xd_fsize(f, &size));
	if (size != (uint64_t)st.st_size) {
		fprintf(stderr, "size mismatch %s: %llu vs %lld\n", p, (unsigned long long)size,
			(long long)st.st_size);
		exit(3);
	}
	buf = malloc(size + 1);
	fd = open(host(p), O_RDONLY);
	if (read(fd, data, size) != (ssize_t)size) {
		perror("host read");
		exit(2);
	}
	close(fd);
	CHECK(xd_pread(f, 0, buf, (uint32_t)size, &done));
	if (done != size || memcmp(buf, data, size)) {
		fprintf(stderr, "content mismatch %s\n", p);
		exit(3);
	}
	free(buf);
	CHECK(xd_close(f));
}

static void op(xd_volume *v)
{
	char p[8192], q[8192];
	uint32_t k = rnd() % 100;
	if (k < 12 && ndirs < 300) { /* mkdir */
		new_name(p, sizeof(p), dirs[rnd() % ndirs], "d");
		CHECK(xd_mkdir(v, p));
		CHECK(mkdir(host(p), 0755) ? errno : 0);
		CHECK(xd_chmod(v, p, 0755));
		add(dirs, &ndirs, p);
	} else if (k < 40 && nfiles < 2000) { /* new file */
		uint32_t size;
		uint32_t s = rnd() % 10;
		size = s < 3 ? rnd() % 4096 : s < 8 ? rnd() % (512u << 10) : s < 9 ? rnd() % (4u << 20) : rnd() % DATA_MAX;
		new_name(p, sizeof(p), dirs[rnd() % ndirs], "f");
		write_file(v, p, size);
		add(files, &nfiles, p);
	} else if (k < 52 && nfiles) { /* overwrite / extend part of a file */
		const char *f = files[rnd() % nfiles];
		struct stat st;
		xd_file *h;
		uint32_t done, len = rnd() % (1u << 20);
		uint64_t off;
		int fd;
		if (stat(host(f), &st))
			return;
		off = rnd() % (st.st_size + 300000);
		fill(data, len);
		CHECK(xd_open(v, f, 02, &h));
		CHECK(xd_pwrite(h, off, data, len, &done));
		CHECK(xd_close(h));
		fd = open(host(f), O_WRONLY);
		if (pwrite(fd, data, len, (off_t)off) != (ssize_t)len) {
			perror("pwrite");
			exit(2);
		}
		close(fd);
	} else if (k < 58 && nfiles) { /* truncate */
		const char *f = files[rnd() % nfiles];
		struct stat st;
		xd_file *h;
		uint64_t ns;
		if (stat(host(f), &st))
			return;
		ns = rnd() % (st.st_size + 200000);
		CHECK(xd_open(v, f, 02, &h));
		CHECK(xd_ftruncate(h, ns));
		CHECK(xd_close(h));
		CHECK(truncate(host(f), (off_t)ns) ? errno : 0);
	} else if (k < 72 && nfiles) { /* delete file */
		int i = rnd() % nfiles;
		CHECK(xd_unlink(v, files[i]));
		CHECK(unlink(host(files[i])) ? errno : 0);
		del_at(files, &nfiles, i);
	} else if (k < 82 && nfiles) { /* rename file */
		int i = rnd() % nfiles;
		new_name(q, sizeof(q), dirs[rnd() % ndirs], "r");
		CHECK(xd_rename(v, files[i], q));
		{
			char hf[8192];
			snprintf(hf, sizeof(hf), "%s", host(files[i]));
			CHECK(rename(hf, host(q)) ? errno : 0);
		}
		free(files[i]);
		files[i] = strdup(q);
	} else if (k < 86 && ndirs > 1) { /* rename dir */
		int i = 1 + rnd() % (ndirs - 1);
		const char *target = dirs[rnd() % ndirs];
		char from[8192];
		if (starts_with_dir(target, dirs[i]))
			return;
		snprintf(from, sizeof(from), "%s", dirs[i]);
		new_name(q, sizeof(q), target, "m");
		CHECK(xd_rename(v, from, q));
		{
			char hf[8192];
			snprintf(hf, sizeof(hf), "%s", host(from));
			CHECK(rename(hf, host(q)) ? errno : 0);
		}
		rename_subtree(from, q);
	} else if (k < 90 && ndirs > 1) { /* recursive rmdir */
		int i = 1 + rnd() % (ndirs - 1);
		char d[8192], cmd[9000];
		snprintf(d, sizeof(d), "%s", dirs[i]);
		CHECK(xd_rmdir_recursive(v, d));
		snprintf(cmd, sizeof(cmd), "rm -rf '%s'", host(d));
		CHECK(system(cmd));
		drop_subtree(d);
	} else if (k < 94) { /* symlink */
		const char *target = (rnd() & 1) ? "../some/where/far/away/that/is/a/long/path/beyond/sixty/characters/long" : "t";
		new_name(p, sizeof(p), dirs[rnd() % ndirs], "l");
		CHECK(xd_symlink(v, target, p));
		CHECK(symlink(target, host(p)) ? errno : 0);
	} else if (nfiles) { /* chmod */
		const char *f = files[rnd() % nfiles];
		uint32_t mode = 0600 | (rnd() % 0200);
		CHECK(xd_chmod(v, f, mode));
		CHECK(chmod(host(f), mode) ? errno : 0);
	}
}

int main(int argc, char **argv)
{
	xd_volume *v;
	off_t size;
	int ops, crash = 0;

	if (argc < 3)
		return 1;
	g_fd = open(argv[1], O_RDWR);
	if (g_fd < 0) {
		perror(argv[1]);
		return 1;
	}
	size = lseek(g_fd, 0, SEEK_END);
	CHECK(xd_mount((uint64_t)size, 512, io_read, io_write, io_flush, NULL, 0, &v));

	if (!strcmp(argv[2], "recover")) {
		printf("needs_recovery=%d\n", xd_needs_recovery(v));
		CHECK(xd_recover(v));
		printf("after=%d\n", xd_needs_recovery(v));
		CHECK(xd_umount(v));
		return 0;
	}
	if (argc < 5)
		return 1;
	mirror = argv[2];
	rng = strtoull(argv[3], NULL, 0) * 2654435761u + 1;
	ops = atoi(argv[4]);
	crash = argc > 5 && !strcmp(argv[5], "crash");

	if (xd_needs_recovery(v))
		CHECK(xd_recover(v));
	CHECK(xd_journal_start(v));
	data = malloc(DATA_MAX + (2u << 20));
	add(dirs, &ndirs, "/");

	for (int i = 0; i < ops; i++)
		op(v);
	for (int i = 0; i < nfiles; i++)
		verify_file(v, files[i]);

	{
		xd_fsinfo info;
		CHECK(xd_info(v, &info));
		printf("files=%d dirs=%d free_blocks=%llu journal=%llu ro=%llu\n", nfiles, ndirs,
		       (unsigned long long)info.free_blocks, (unsigned long long)info.journal_active,
		       (unsigned long long)info.read_only);
	}
	if (crash) {
		CHECK(xd_flush(v));
		printf("crash: exiting without unmount\n");
		_exit(0);
	}
	CHECK(xd_umount(v));
	return 0;
}
