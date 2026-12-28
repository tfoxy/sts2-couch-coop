#!/usr/bin/env bash
# The Godot editor that exports the client pack: the non-mono build of the version the app runs on. The game
# and this repository's mise.toml stay on the game's own engine.

COUCH_PACK_GODOT_VERSION=4.8

# Print the editor's path: COUCH_PACK_GODOT, or the one mise installed. Prints nothing without either.
couch_pack_godot() {
  if [[ -n "${COUCH_PACK_GODOT:-}" ]]; then
    printf '%s\n' "$COUCH_PACK_GODOT"
    return
  fi
  command -v mise >/dev/null 2>&1 || return 0
  local install
  install="$(mise where "godot@$COUCH_PACK_GODOT_VERSION-stable" 2>/dev/null)" || return 0
  # The name of the binary depends on the mise version that installed it.
  if [[ -x "$install/bin/godot" ]]; then
    printf '%s\n' "$install/bin/godot"
  else
    printf '%s\n' "$install/Godot_v$COUCH_PACK_GODOT_VERSION-stable_linux.x86_64"
  fi
}

# Whether the editor at $1 is the official non-mono build of that version.
couch_pack_godot_matches() {
  [[ -n "$1" && -x "$1" ]] && [[ "$("$1" --version 2>/dev/null || true)" = "$COUCH_PACK_GODOT_VERSION".stable.official.* ]]
}
