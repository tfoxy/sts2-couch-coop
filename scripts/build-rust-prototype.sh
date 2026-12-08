#!/usr/bin/env bash
set -euo pipefail
[ -n "${RIG_EXEC_HELD:-}${STS2_HEAVY_REENTRY:-}" ] || STS2_HEAVY_REENTRY=1 exec "$(dirname "${BASH_SOURCE[0]}")/heavy.sh" build-rust-prototype -- bash "$0" "$@"
unset STS2_HEAVY_REENTRY

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/renderer-source-roots.sh
source "$repo_root/scripts/lib/renderer-source-roots.sh"
gsw_root="$(couchcoop_scenewire_root "$repo_root")"
# Physical path: from a worktree the default goes through the .worktrees/godot-scenewire symlink, and cargo keys its
# units on the path it is handed, so the same crates built via both paths poison one shared target dir.
gsw_root="$(cd "$gsw_root" 2>/dev/null && pwd -P || printf '%s' "$gsw_root")"
build_script="$gsw_root/packages/canvas-rs/rust-prototype/scripts/build-web.sh"
if [[ ! -f "$build_script" ]]; then
  echo "Rust renderer source missing: $build_script (set COUCHCOOP_SCENEWIRE_ROOT to the Scenewire checkout)" >&2
  exit 1
fi

export GSW_RUST_PROTOTYPE_OUT="$repo_root/.sts2/rust-prototype-web"
couchcoop_localize_output_dir "$GSW_RUST_PROTOTYPE_OUT"
bash "$build_script"
for name in rust_prototype.js rust_prototype_bg.wasm; do
  if [[ ! -s "$GSW_RUST_PROTOTYPE_OUT/$name" ]]; then
    echo "Rust renderer build did not produce $GSW_RUST_PROTOTYPE_OUT/$name" >&2
    exit 1
  fi
done
