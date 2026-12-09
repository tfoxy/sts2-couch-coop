#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/.." && pwd)"
# shellcheck source=../scripts/lib/renderer-source-roots.sh
source "$REPO_ROOT/scripts/lib/renderer-source-roots.sh"
EDITOR="${COUCH_PACK_GODOT:-$(mise where godot@4.5.1-stable)/Godot_v4.5.1-stable_linux.x86_64}"
[[ "$("$EDITOR" --version)" = 4.5.1.stable.official.* ]] || { echo 'non-mono Godot 4.5.1 required' >&2; exit 1; }
mkdir -p "$HERE/build"
python3 - "$HERE" <<'PY'
import shutil, sys
from pathlib import Path
here = Path(sys.argv[1])
stage = here / 'build/project'
if stage.exists():
    shutil.rmtree(stage)
stage.mkdir()
for name in ['project.godot', 'export_presets.cfg']:
    shutil.copy2(here / name, stage / name)
shutil.copytree(here / 'packs', stage / 'packs')
PY
run_editor() {
  local log="$1"
  shift
  if ! env -u DISPLAY -u WAYLAND_DISPLAY timeout 120 "$EDITOR" --headless --path "$HERE/build/project" "$@" > "$HERE/build/$log" 2>&1; then
    tail -50 "$HERE/build/$log" >&2
    return 1
  fi
  if rg 'SCRIPT ERROR:|Parse Error:|Failed to load script|ERROR:' "$HERE/build/$log"; then return 1; fi
}
run_editor import.log --import
run_editor export.log --export-pack Pack "$HERE/build/seat.pck"
node "$HERE/tests/inspect-pack.mjs" "$HERE/build/seat.pck" "$(couchcoop_scenewire_root "$REPO_ROOT")" > "$HERE/build/pack-files.json"
python3 - "$HERE/build" <<'PY'
import hashlib, json, sys
from pathlib import Path
out = Path(sys.argv[1])
pack = out / 'seat.pck'
sha = hashlib.sha256(pack.read_bytes()).hexdigest()
pack.replace(out / (sha + '.pck'))
(out / 'manifest.json').write_text(json.dumps({
    'packVersion': 'couch-seat-spike-1', 'sha256': sha, 'entry': 'res://packs/couch-seat/entry.tscn'
}, indent=2) + '\n')
PY
echo "client pack: $HERE/build/manifest.json"
