#!/usr/bin/env bash
# Builds xd_stress against the native layer and checks it against e2fsprogs:
# random writes on images made by mke2fs with different feature sets, then e2fsck -fn must find
# nothing and `debugfs rdump` must match the host mirror. A second pass leaves the journal
# unfinished (as an unsafe removal), replays it with xd_recover and checks again.
#   native/tests/run_stress.sh [ops] [seeds]
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
ops="${1:-400}"
seeds="${2:-1 2}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

"$here/../build.sh" "$work/lib" >/dev/null
gcc -O1 -g -I"$here/../extdrive" "$here/xd_stress.c" -L"$work/lib" -lextdrive_native \
    -Wl,-rpath,"$work/lib" -o "$work/xd_stress"

configs=(
  "ext4-default|-t ext4"
  "ext4-1k|-t ext4 -b 1024"
  "ext4-no64-orphanfile|-t ext4 -O ^64bit,orphan_file"
  "ext4-csumseed|-t ext4 -O metadata_csum_seed"
  "ext4-nocsum|-t ext4 -O ^metadata_csum,uninit_bg"
  "ext3|-t ext3"
  "ext2|-t ext2"
  "ext2-1k|-t ext2 -b 1024"
)

fail=0
compare() { # mirror image label
  local m="$1" img="$2" label="$3" dump="$work/dump"
  rm -rf "$dump"; mkdir "$dump"
  debugfs -R "rdump / $dump" "$img" >/dev/null 2>&1
  rm -rf "$dump/lost+found"
  if ! diff -r --no-dereference "$m" "$dump" >"$work/diff.txt" 2>&1; then
    echo "  FAIL $label: content differs"; head -20 "$work/diff.txt"; fail=1; return
  fi
  if ! diff <(cd "$m" && find . -printf '%p %y %m\n' | sort) \
            <(cd "$dump" && find . -printf '%p %y %m\n' | sort) >"$work/diff.txt"; then
    echo "  FAIL $label: modes differ"; head -20 "$work/diff.txt"; fail=1; return
  fi
}

for cfg in "${configs[@]}"; do
  name="${cfg%%|*}"; args="${cfg#*|}"
  for seed in $seeds; do
    img="$work/$name.img"; m="$work/mirror"
    rm -f "$img"; rm -rf "$m"; mkdir "$m"
    truncate -s 384M "$img"
    mke2fs -q -F $args -L test "$img"
    "$work/xd_stress" "$img" "$m" "$seed" "$ops" >"$work/out.txt" || { echo "  FAIL $name/$seed: stress"; cat "$work/out.txt"; fail=1; continue; }
    if ! e2fsck -fn "$img" >"$work/fsck.txt" 2>&1; then
      echo "  FAIL $name/$seed: e2fsck"; head -30 "$work/fsck.txt"; fail=1; continue
    fi
    compare "$m" "$img" "$name/$seed"
    echo "ok   $name seed=$seed $(cat "$work/out.txt")"

    # unsafe removal: journal left with committed transactions
    "$work/xd_stress" "$img" "$m" "$((seed + 100))" "$((ops / 2))" crash >"$work/out.txt" || { echo "  FAIL $name/$seed: crash run"; cat "$work/out.txt"; fail=1; continue; }
    state="$(dumpe2fs -h "$img" 2>/dev/null | grep -i 'features' | grep -o needs_recovery || true)"
    "$work/xd_stress" "$img" recover >"$work/rec.txt"
    if ! e2fsck -fn "$img" >"$work/fsck.txt" 2>&1; then
      echo "  FAIL $name/$seed: e2fsck after recovery"; head -30 "$work/fsck.txt"; fail=1; continue
    fi
    compare "$m" "$img" "$name/$seed after recovery"
    echo "ok   $name seed=$seed crash+recover (${state:-clean}) $(tr '\n' ' ' <"$work/rec.txt")"
  done
done
exit $fail
