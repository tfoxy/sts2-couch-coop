#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/.." && pwd)"
# shellcheck source=../scripts/lib/renderer-source-roots.sh
source "$REPO_ROOT/scripts/lib/renderer-source-roots.sh"
APP="$(couchcoop_couch_client_root "$REPO_ROOT")"
mkdir -p "$HERE/build"
"$HERE/build.sh" | tee "$HERE/build/build.log"
# shellcheck source=../scripts/lib/client-pack-godot.sh
source "$REPO_ROOT/scripts/lib/client-pack-godot.sh"
EDITOR="$(couch_pack_godot)"
mkdir -p "$HERE/build/project/tests"
cp "$HERE/tests/offline.gd" "$HERE/build/project/tests/"
shell_args=()
if [[ -d "$APP/build/shell" ]]; then
  fingerprint="$(sed -n 's/^publisher fingerprint: //p' "$HERE/build/build.log")"
  shell_args=(--shell "$APP/build/shell" "$APP/scripts/serve-pack.py" "$fingerprint")
else
  echo "SKIP: native shell leg needs $APP/build/shell from $APP/scripts/build-android-shell.sh"
fi
python3 "$HERE/tests/fake_host.py" "$EDITOR" "$HERE/build/project" "$HERE/build" "${shell_args[@]}"
