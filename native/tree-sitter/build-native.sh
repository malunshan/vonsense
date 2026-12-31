#!/usr/bin/env bash
set -euo pipefail
rid=$1 dest=$2
cd "$(dirname "$0")"
case "$(uname -s)" in
  Darwin) os=osx; suffix=dylib; link=(-dynamiclib -Wl,-exported_symbols_list,exports.osx -Wl,-install_name,@rpath/libtree-sitter-bundle.dylib); hash=(shasum -a 256);;
  Linux) os=linux; suffix=so; link=(-shared -Wl,--version-script=exports.map -Wl,-z,defs); hash=(sha256sum);;
  *) exit 1;;
esac
case "$(uname -m)" in
  x86_64) arch=x64;;
  arm64|aarch64) arch=arm64;;
  *) exit 1;;
esac
[[ "$rid" == "$os-$arch" ]] || { echo "Expected $os-$arch, got $rid"; exit 1; }
mkdir -p "$dest"
until mkdir "$dest/lock" 2>/dev/null; do
  (( SECONDS < 600 )) || { echo "Native build lock timed out: $dest"; exit 1; }
  sleep 1
done
trap 'rmdir "$dest/lock"' EXIT
tmp=$(mktemp -d "$dest/work.XXXXXXXX")
trap 'rm -rf "$tmp"; rmdir "$dest/lock"' EXIT
flags=(-std=c11 -O2 -fPIC -fvisibility=hidden -D_DEFAULT_SOURCE -D_DARWIN_C_SOURCE)
if [[ "${3:-}" == fixture ]]; then
  target=libinvalid_language.$suffix
  sources=(../../tests/VonSense.Tests/invalid_language.c)
  link=("${link[0]}")
  if [[ "$os" == osx ]]; then
    link+=(-Wl,-install_name,@rpath/libinvalid_language.dylib)
  fi
else
  target=libtree-sitter-bundle.$suffix
  sources=()
  while IFS= read -r file || [[ -n "$file" ]]; do
    file=${file%$'\r'}
    [[ -n "$file" ]] && sources+=("$file")
  done < sources.txt
fi
key=$({
  echo "$rid ${flags[*]} ${link[*]}"
  clang --version
  git ls-files --stage vendor grammars
  "${hash[@]}" build-native.sh exports.def exports.osx exports.map sources.txt "${sources[@]}"
  if [[ "${3:-}" != fixture ]]; then
    find vendor/tree-sitter/lib/{src,include} grammars/*/src grammars/typescript/{typescript/src,tsx/src,common} \
      -type f \( -name '*.h' -o -name '*.inc' -o -name '*.c' \) -print | LC_ALL=C sort | while IFS= read -r path; do
        "${hash[@]}" "$path"
      done
  fi
} | "${hash[@]}")
if [[ -f "$dest/$target" && -f "$dest/fingerprint" && "$key" == "$(cat "$dest/fingerprint")" ]]; then
  echo "$target fingerprint cache hit"
  exit 0
fi
# Bash 3.2 has no wait -n. Drain all started jobs before removing the temporary directory.
i=0
next=0
failed=0
pids=()
for file in "${sources[@]}"; do
  if (( i - next == 4 )); then
    wait "${pids[next]}" || failed=1
    next=$((next+1))
    if (( failed )); then break; fi
  fi
  clang "${flags[@]}" -I"$(dirname "$file")" -Ivendor/tree-sitter/lib/include -c "$file" -o "$tmp/$i.o" &
  pids[i]=$!
  i=$((i+1))
done
while (( next < i )); do
  wait "${pids[next]}" || failed=1
  next=$((next+1))
done
if (( failed )); then exit 1; fi
clang "${link[@]}" "$tmp"/*.o -o "$tmp/$target"
if [[ "${3:-}" != fixture ]]; then
  if [[ "$os" == osx ]]; then
    nm -gUj "$tmp/$target" | sed 's/^_//' > "$tmp/exports"
  else
    nm -D --defined-only "$tmp/$target" | awk 'NF >= 3 {print $3}' > "$tmp/exports"
  fi
  diff <(tail -n +2 exports.def | tr -d '\r' | LC_ALL=C sort) <(LC_ALL=C sort "$tmp/exports")
fi
mv -f "$tmp/$target" "$dest/$target"
echo "$key" > "$dest/fingerprint"
