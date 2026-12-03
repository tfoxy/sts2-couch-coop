#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
message='COUCHCOOP_GSW_ROOT was renamed. Set COUCHCOOP_SCENEWIRE_ROOT and COUCHCOOP_SCENE_WEB_ROOT instead.'

reject_legacy_root() {
  local name="$1"
  shift
  if COUCHCOOP_GSW_ROOT= "$@" > "$scratch/$name.log" 2>&1; then
    echo "FAIL: $name accepted the old renderer root" >&2
    return 1
  fi
  if ! grep -Fq "$message" "$scratch/$name.log"; then
    cat "$scratch/$name.log" >&2
    return 1
  fi
}

reject_legacy_root capture-records bash "$repo_root/scripts/check-render-capture-records.sh"
cd "$repo_root/frontend"
reject_legacy_root vite node --input-type=module -e '
  import { loadConfigFromFile } from "vite";
  await loadConfigFromFile({ command: "serve", mode: "development" }, "vite.config.ts");
'
echo 'renderer source root rename: 2 checks passed'
