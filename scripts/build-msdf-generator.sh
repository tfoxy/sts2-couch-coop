#!/usr/bin/env bash
set -euo pipefail
[ -n "${RIG_EXEC_HELD:-}${STS2_HEAVY_REENTRY:-}" ] || STS2_HEAVY_REENTRY=1 exec "$(dirname "${BASH_SOURCE[0]}")/heavy.sh" build-msdf-generator -- bash "$0" "$@"
unset STS2_HEAVY_REENTRY

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/renderer-source-roots.sh
source "$repo_root/scripts/lib/renderer-source-roots.sh"
gsw_root="$(couchcoop_scene_web_root "$repo_root")"
# Physical path: from a worktree the default goes through the .worktrees/godot-scene-web symlink, and cargo keys its
# units on the path it is handed, so the same crates built via both paths poison one shared target dir.
gsw_root="$(cd "$gsw_root" 2>/dev/null && pwd -P || printf '%s' "$gsw_root")"
build_script="$gsw_root/packages/canvas/msdf-generator/scripts/build-web.sh"
if [[ ! -f "$build_script" ]]; then
  echo "MSDF generator source missing: $build_script (set COUCHCOOP_SCENE_WEB_ROOT to the GSW checkout)" >&2
  exit 1
fi

export GSW_MSDF_GENERATOR_OUT="$repo_root/.sts2/msdf-generator-web"
couchcoop_localize_output_dir "$GSW_MSDF_GENERATOR_OUT"
bash "$build_script"
for name in msdf_generator.js msdf_generator_bg.wasm; do
  if [[ ! -s "$GSW_MSDF_GENERATOR_OUT/$name" ]]; then
    echo "MSDF generator build did not produce $GSW_MSDF_GENERATOR_OUT/$name" >&2
    exit 1
  fi
done
