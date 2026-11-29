#!/usr/bin/env bash
# Exercise module-only staging without a native toolchain or an FMOD SDK.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
mkdir -p "$scratch/gsw/experiments/render-stream/scripts/lib" "$scratch/bin"
cat > "$scratch/gsw/experiments/render-stream/scripts/lib/llvm-mingw.sh" <<'MINGW'
llvm_mingw_ensure() { export LLVM_MINGW_ROOT="$FMOD_FIXTURE_TOOLCHAIN"; }
MINGW
cat > "$scratch/bin/uname" <<'UNAME'
#!/usr/bin/env bash
if [[ "${FMOD_FIXTURE_MACOS:-0}" == 1 ]]; then echo Darwin; else exec /usr/bin/uname "$@"; fi
UNAME
cat > "$scratch/bin/cmake" <<'CMAKE'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == -S ]]; then
  [[ "${FMOD_FIXTURE_MODE:-}" != configure-fail ]] || exit 1
  mkdir -p "$4"
  library=libgrc_fmod.so
  if [[ "$*" == *CMAKE_TOOLCHAIN_FILE=* ]]; then library=grc_fmod.dll; fi
  if [[ "$*" == *CMAKE_OSX_ARCHITECTURES=* ]]; then
    [[ "$*" == *-DCMAKE_OSX_DEPLOYMENT_TARGET=10.15* ]]
    library=libgrc_fmod.dylib
  fi
  if [[ "${FMOD_FIXTURE_MODE:-}" == wrong-windows-name ]]; then library=libgrc_fmod.dll; fi
  printf '%s\n' "$library" > "$4/library-name"
else
  [[ "$*" == *'--target grc_fmod'* ]]
  [[ "${FMOD_FIXTURE_MODE:-}" != build-fail ]] || exit 1
  [[ "${FMOD_FIXTURE_MODE:-}" != missing ]] || exit 0
  printf 'module\n' > "$2/$(cat "$2/library-name")"
  printf 'metadata\n' > "$2/source-stamp"
  printf 'metadata\n' > "$2/build-info.txt"
fi
CMAKE
chmod +x "$scratch/bin/cmake" "$scratch/bin/uname"
stage() {
  PATH="$scratch/bin:$PATH" FMOD_FIXTURE_TOOLCHAIN="$scratch/toolchain" CMAKE="$scratch/bin/cmake" \
    COUCHCOOP_GSW_ROOT="$scratch/gsw" COUCHCOOP_RENDER_CAPTURE_OUT="$scratch/out" \
    bash "$repo_root/scripts/build-render-capture.sh" --target "${1:-linux}" --fmod-only
}
stage
[[ "$(find "$scratch/out/linux" -type f -printf '%f\n')" == libgrc_fmod.so ]]
for mode in configure-fail build-fail missing; do
  rm -rf "$scratch/out"
  if FMOD_FIXTURE_MODE="$mode" stage >"$scratch/$mode.log" 2>&1; then
    echo "FAIL: accepted $mode" >&2; exit 1
  fi
  grep -Fq 'linux FMOD host module build' "$scratch/$mode.log"
done
stage windows
[[ "$(find "$scratch/out/windows" -type f -printf '%f\n')" == grc_fmod.dll ]]
rm -rf "$scratch/out/windows" "$scratch/out/fmod-windows"
if FMOD_FIXTURE_MODE=wrong-windows-name stage windows >"$scratch/windows-name.log" 2>&1; then
  echo 'FAIL: accepted prefixed Windows DLL' >&2; exit 1
fi
grep -Fq 'windows FMOD host module build is missing grc_fmod.dll' "$scratch/windows-name.log"
FMOD_FIXTURE_MACOS=1 stage macos
[[ "$(find "$scratch/out/macos" -type f -printf '%f\n')" == libgrc_fmod.dylib ]]
mkdir -p "$scratch/bundle"
printf 'module\n' > "$scratch/bundle/libgrc_fmod.dylib"
COUCHCOOP_GSW_ROOT="$scratch/gsw" COUCHCOOP_RENDER_CAPTURE_OUT="$scratch/out" \
  bash "$repo_root/scripts/build-render-capture.sh" --target macos --from "$scratch/bundle" --fmod-only
cmp "$scratch/bundle/libgrc_fmod.dylib" "$scratch/out/macos/libgrc_fmod.dylib"
rm "$scratch/bundle/libgrc_fmod.dylib"
if COUCHCOOP_GSW_ROOT="$scratch/gsw" COUCHCOOP_RENDER_CAPTURE_OUT="$scratch/out" \
  bash "$repo_root/scripts/build-render-capture.sh" --target macos --from "$scratch/bundle" --fmod-only >"$scratch/missing-macos.log" 2>&1; then
  echo 'FAIL: accepted missing macos module' >&2; exit 1
fi
grep -Fq 'macos bundle is missing libgrc_fmod.dylib' "$scratch/missing-macos.log"
echo 'test-build-render-capture-fmod: 9 cases passed'
