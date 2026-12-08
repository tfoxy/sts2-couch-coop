#!/usr/bin/env bash
# Build the "Use new renderer (Beta)" core: Scenewire's render-stream client wasm
# (packages/render-stream-client/scripts/build-web.sh) into ignored local state, where the frontend's
# `renderStreamClientAssets()` Vite plugin serves it. Honours COUCHCOOP_SCENEWIRE_ROOT like
# build-rust-prototype.sh. Nothing it writes is committed.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/renderer-source-roots.sh
source "$repo_root/scripts/lib/renderer-source-roots.sh"
gsw_root="$(couchcoop_scenewire_root "$repo_root")"
# Physical path: from a worktree the default goes through the .worktrees/godot-scenewire symlink, and cargo keys its
# units on the path it is handed, so the same crates built via both paths poison one shared target dir.
gsw_root="$(cd "$gsw_root" 2>/dev/null && pwd -P || printf '%s' "$gsw_root")"
build_script="$gsw_root/packages/render-stream-client/scripts/build-web.sh"
if [[ ! -f "$build_script" ]]; then
  echo "render-stream client source missing: $build_script (set COUCHCOOP_SCENEWIRE_ROOT to the Scenewire checkout)" >&2
  exit 1
fi

export GSW_RENDER_STREAM_CLIENT_OUT="$repo_root/.sts2/render-stream-client-web"
couchcoop_localize_output_dir "$GSW_RENDER_STREAM_CLIENT_OUT"
bash "$build_script"
for name in rs_gsw_wasm_client.js rs_gsw_wasm_bg.wasm build.json; do
  if [[ ! -s "$GSW_RENDER_STREAM_CLIENT_OUT/$name" ]]; then
    echo "render-stream client build did not produce $GSW_RENDER_STREAM_CLIENT_OUT/$name" >&2
    exit 1
  fi
done
for name in basis_transcoder.wasm basis-worker.js; do
  if [[ ! -s "$GSW_RENDER_STREAM_CLIENT_OUT/$name" ]]; then
    echo "render-stream client: warning: compressed textures unavailable, missing $GSW_RENDER_STREAM_CLIENT_OUT/$name" >&2
    break
  fi
done
