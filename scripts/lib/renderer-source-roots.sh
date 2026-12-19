#!/usr/bin/env bash
# Source before resolving renderer and native client checkouts.
if [[ -n "${COUCHCOOP_GSW_ROOT+x}" ]]; then
  echo 'COUCHCOOP_GSW_ROOT was renamed. Set COUCHCOOP_SCENEWIRE_ROOT and COUCHCOOP_SCENE_WEB_ROOT instead.' >&2
  exit 1
fi

couchcoop_scenewire_root() {
  printf '%s\n' "${COUCHCOOP_SCENEWIRE_ROOT:-$1/../godot-scenewire}"
}

couchcoop_scene_web_root() {
  printf '%s\n' "${COUCHCOOP_SCENE_WEB_ROOT:-$1/../godot-scene-web}"
}

# A linked worktree (under .worktrees/) has no godot-couch-client beside it, so the default falls back to
# the sibling of the main checkout, found through the shared git directory.
couchcoop_couch_client_root() {
  if [[ -n "${COUCHCOOP_COUCH_CLIENT_ROOT:-}" ]]; then
    printf '%s\n' "$COUCHCOOP_COUCH_CLIENT_ROOT"
    return
  fi
  local root="$1/../godot-couch-client" common
  if [[ ! -e "$root" ]] && common="$(git -C "$1" rev-parse --path-format=absolute --git-common-dir 2>/dev/null)"; then
    common="${common%/.git}"
    [[ ! -e "$common/../godot-couch-client" ]] || root="$common/../godot-couch-client"
  fi
  printf '%s\n' "$root"
}

# A new worktree links its generated wasm output dirs to the main checkout's so readers (vitest, Vite) work
# at once. A build must never write through that link: it would replace the build every other checkout
# loads. Turn a linked output dir into a real worktree-local copy of it before a producer writes there.
couchcoop_localize_output_dir() {
  local dir="$1" staging
  [[ -L "$dir" ]] || return 0
  staging="$dir.localize.$$"
  rm -rf "$staging"
  mkdir -p "$staging"
  if [[ -d "$dir" ]]; then
    cp -pR "$dir/." "$staging/"
  fi
  rm "$dir"
  mv "$staging" "$dir"
}
