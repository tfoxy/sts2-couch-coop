#!/usr/bin/env bash
# Build one freestanding predictor for both installed clients.
set -euo pipefail
repo=$(cd "$(dirname "$0")/.." && pwd -P)
out="${1:-$repo/client-guest/build/predictor.wasm}"
mkdir -p "$(dirname "$out")"
# Input starts at address zero. Keep the linker data and stack above the
# protocol regions. Bulk-memory copies require no imported C runtime.
"$repo/scripts/heavy.sh" client-guest -- "${CLANG:-clang}" --target=wasm32-unknown-unknown \
  -std=c11 -Oz -Wall -Wextra -Werror -nostdlib -fno-builtin -ffp-contract=off \
  -fno-delete-null-pointer-checks -mbulk-memory -Wl,--no-entry,--export-memory,--export=step \
  -Wl,--global-base=40960,--initial-memory=262144,--max-memory=262144,--strip-all \
  "$repo/client-guest/predictor.c" -o "$out"
wc -c "$out"
