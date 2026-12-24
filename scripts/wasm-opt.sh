#!/usr/bin/env bash
# Optimize a WebAssembly module in place with the pinned wasm-opt (Binaryen):
#   scripts/wasm-opt.sh FILE LEVEL [wasm-opt options...]
# Every build of a module goes through here, so an unoptimized one never ships by accident. The tool is
# $WASM_OPT, else the pinned version on PATH, else the one mise installs.
set -euo pipefail
version=123
file="$(realpath "$1")"
shift

pinned() {
  local have
  have="$("$@" --version 2>/dev/null)" || return 1
  [[ "$have" == "wasm-opt version $version" || "$have" == "wasm-opt version $version "* ]]
}

# From /, so that no checkout's mise.toml has to be trusted for it.
from_mise() { (cd / && mise exec "aqua:WebAssembly/binaryen@$version" -- wasm-opt "$@"); }

if pinned "${WASM_OPT:-wasm-opt}"; then
  tool=("${WASM_OPT:-wasm-opt}")
elif [[ -z "${WASM_OPT:-}" ]] && command -v mise >/dev/null && pinned from_mise; then
  tool=(from_mise)
else
  echo "wasm-opt $version is required: install Binaryen $version (mise does it by itself) or set WASM_OPT." >&2
  exit 1
fi

"${tool[@]}" "$@" "$file" -o "$file.opt"
mv -f "$file.opt" "$file"
