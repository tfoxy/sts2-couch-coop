#!/usr/bin/env bash
# Build one freestanding predictor for both installed clients.
set -euo pipefail
repo=$(cd "$(dirname "$0")/.." && pwd -P)
out="${1:-$repo/client-guest/build/predictor.wasm}"

clang="${CLANG:-}"
ndk_version=27.2.12479018
if [[ -z "$clang" ]]; then
  for sdk in "${ANDROID_SDK_ROOT:-}" "${ANDROID_HOME:-}" "${HOME:+$HOME/.local/android-sdk}"; do
    [[ -n "$sdk" ]] || continue
    for bin in "$sdk/ndk/$ndk_version/toolchains/llvm/prebuilt/"*/bin; do
      for suffix in '' .exe; do
        if [[ -x "$bin/clang$suffix" && -x "$bin/wasm-ld$suffix" ]]; then
          clang="$bin/clang$suffix"
          break 3
        fi
      done
    done
  done
  if [[ -z "$clang" ]] && command -v wasm-ld >/dev/null; then
    clang="$(command -v clang || true)"
  fi
fi
if [[ -z "$clang" ]] || ! command -v "$clang" >/dev/null; then
  echo "Predictor build needs LLVM Clang with wasm-ld. Set CLANG, install Android NDK $ndk_version, or put clang and wasm-ld on PATH. To build without the predictor, pass -p:CouchClientPredictor=false to dotnet." >&2
  exit 1
fi

mkdir -p "$(dirname "$out")"
tmp="$(mktemp "$out.XXXXXX")"
trap 'rm -f "$tmp"' EXIT
# Input starts at address zero. Keep the linker data and stack above the
# protocol regions. Bulk-memory copies require no imported C runtime.
"$repo/scripts/heavy.sh" client-guest -- "$clang" --target=wasm32-unknown-unknown \
  -std=c11 -Oz -Wall -Wextra -Werror -nostdlib -fno-builtin -ffp-contract=off \
  -fno-delete-null-pointer-checks -mbulk-memory -Wl,--no-entry,--export-memory,--export=step \
  -Wl,--global-base=40960,--initial-memory=262144,--max-memory=262144,--strip-all \
  "$repo/client-guest/predictor.c" -o "$tmp" || {
    status=$?
    echo "To build without the predictor, pass -p:CouchClientPredictor=false to dotnet." >&2
    exit "$status"
  }
"$repo/scripts/wasm-opt.sh" "$tmp" -Oz --enable-bulk-memory
if ! cmp -s "$tmp" "$out"; then
  mv -f "$tmp" "$out"
fi
wc -c "$out"
