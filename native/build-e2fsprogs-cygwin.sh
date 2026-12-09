#!/usr/bin/env bash
# Builds e2fsck.exe and mke2fs.exe of e2fsprogs for Windows in a Cygwin shell (CI: build.yml) and copies them
# with the Cygwin DLLs they need to <out-dir>:
#   native/build-e2fsprogs-cygwin.sh native/bin/win-x64/tools
# Cygwin names Windows disks /dev/sda (\\.\PhysicalDrive0), /dev/sdb..., which ExtDrive passes to e2fsck with the
# partition offset as an io option ("/dev/sdb?offset=4194304").
set -euo pipefail
set -x
version="${E2FSPROGS_VERSION:-1.47.4}"
out="$(realpath -m "${1:?output directory}")"
work="$(mktemp -d)"
mkdir -p "$out"

cd "$work"
curl -fsSL -o e2fsprogs.tar.gz "https://github.com/tytso/e2fsprogs/archive/refs/tags/v${version}.tar.gz"
tar xzf e2fsprogs.tar.gz
cd "e2fsprogs-${version}"

# Cygwin declares _get_osfhandle in <io.h>; GCC 14 rejects implicit declarations.
sed -i 's|#include "winioctl.h"|#include "winioctl.h"\n#ifdef __CYGWIN__\n#include <io.h>\n#endif|' lib/ext2fs/getsize.c

./configure --disable-nls --disable-fuse2fs --disable-uuidd --disable-defrag --disable-imager \
            --disable-e2initrd-helper --disable-debugfs --disable-tdb --without-libarchive \
            --disable-elf-shlibs --disable-bsd-shlibs \
            CFLAGS="-O2 -Wno-error=implicit-function-declaration -Wno-error=incompatible-pointer-types -Wno-error=int-conversion"
make -j"$(nproc)" libs
make -j"$(nproc)" -C e2fsck e2fsck
make -j"$(nproc)" -C misc mke2fs mke2fs.conf

cp e2fsck/e2fsck.exe misc/mke2fs.exe "$out/"
# mke2fs reads its defaults from /etc/mke2fs.conf; without the file it uses built-in ones (ext2). Ship the
# standard configuration next to it; ExtDrive and the tests point MKE2FS_CONFIG at it.
cp misc/mke2fs.conf "$out/mke2fs.conf"
cp NOTICE "$out/e2fsprogs-NOTICE.txt" 2>/dev/null || true
cp COPYING "$out/e2fsprogs-COPYING.txt" 2>/dev/null || true

# Cygwin runtime DLLs used by the programs (cygwin1.dll and anything else from /usr/bin).
cp /usr/bin/cygwin1.dll "$out/"
for exe in "$out/e2fsck.exe" "$out/mke2fs.exe"; do
  ldd "$exe" || true
  ldd "$exe" | awk '$3 ~ /^\/usr\/bin\// {print $3}' | while read -r dll; do cp -u "$dll" "$out/"; done
done
cp /usr/share/doc/Cygwin/CYGWIN_LICENSE "$out/cygwin-LICENSE.txt" 2>/dev/null || true

"$out/e2fsck.exe" -V || true
ls -l "$out"
