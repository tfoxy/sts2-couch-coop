#!/usr/bin/env bash
# Source before resolving either renderer checkout.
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
