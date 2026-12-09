#!/usr/bin/env bash
# Builds the ExtDrive native library (lwext4 + flat C API).
#   native/build.sh <out-dir>            -> libextdrive_native.so (Linux, used by the Core tests)
#   native/build.sh <out-dir> windows    -> extdrive_native.dll  (MSYS2 MINGW64 shell or mingw-w64 cross gcc)
# CC can be overridden (CC=x86_64-w64-mingw32-gcc native/build.sh out windows).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:?output directory}"
target="${2:-linux}"
mkdir -p "$out"
CC="${CC:-gcc}"

defs=(
  -DCONFIG_USE_DEFAULT_CFG=1
  -DCONFIG_HAVE_OWN_ERRNO=1
  -DCONFIG_HAVE_OWN_OFLAGS=1
  -DCONFIG_HAVE_OWN_ASSERT=1
  -DCONFIG_DEBUG_PRINTF=0
  -DCONFIG_DEBUG_ASSERT=0
  -DCONFIG_BLOCK_DEV_CACHE_SIZE=1024
  -DCONFIG_EXT4_BLOCKDEVS_COUNT=8
  -DCONFIG_EXT4_MOUNTPOINTS_COUNT=8
  -DVERSION=\"extdrive\"
)
srcs=("$here"/lwext4/src/*.c "$here"/extdrive/extdrive.c)
flags=(-O2 -std=gnu99 -fvisibility=hidden -fno-strict-aliasing -Wall -Wno-unused-function -Wno-unused-variable
       -I"$here/lwext4/include" -I"$here/extdrive")

if [ "$target" = "windows" ]; then
  "$CC" -shared "${flags[@]}" "${defs[@]}" "${srcs[@]}" -static-libgcc \
        -Wl,--no-insert-timestamp -o "$out/extdrive_native.dll"
  echo "built $out/extdrive_native.dll"
else
  "$CC" -shared -fPIC "${flags[@]}" "${defs[@]}" "${srcs[@]}" -o "$out/libextdrive_native.so"
  echo "built $out/libextdrive_native.so"
fi
