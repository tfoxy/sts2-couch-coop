#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/.." && pwd)"
KEY="${COUCH_PACK_SIGNING_KEY:-}"
if [[ -z "$KEY" ]]; then
  if [[ ! -d "$REPO_ROOT/private" ]]; then
    echo 'No private companion directory. Set COUCH_PACK_SIGNING_KEY to a key outside the checkout.' >&2
    exit 1
  fi
  KEY="$REPO_ROOT/private/keys/couch-pack-dev.pem"
fi
# shellcheck source=../scripts/lib/renderer-source-roots.sh
source "$REPO_ROOT/scripts/lib/renderer-source-roots.sh"
SCENEWIRE="$(couchcoop_scenewire_root "$REPO_ROOT")"
SIGN_PACK="$(couchcoop_couch_client_root "$REPO_ROOT")/tools/sign-pack.py"
EDITOR="${COUCH_PACK_GODOT:-$(mise where godot@4.5.1-stable)/Godot_v4.5.1-stable_linux.x86_64}"
[[ "$("$EDITOR" --version)" = 4.5.1.stable.official.* ]] || { echo 'non-mono Godot 4.5.1 required' >&2; exit 1; }
[[ -f "$SIGN_PACK" ]] || { echo 'Couch Client signing tool unavailable (set COUCHCOOP_COUCH_CLIENT_ROOT)' >&2; exit 1; }

PACK_VERSION="$(git -C "$REPO_ROOT" rev-parse --short HEAD)"
TREE_STATUS="$(git -C "$REPO_ROOT" status --porcelain)"
if [[ -n "$TREE_STATUS" ]]; then
  PACK_VERSION+=".dirty"
fi
FIELDS="$(python3 - "$REPO_ROOT" "$SCENEWIRE" "$PACK_VERSION" <<'PY'
import json, re, sys
from pathlib import Path

root, scenewire = map(Path, sys.argv[1:3])
package_json = root / "package.json"
if not package_json.is_file():
    package_json = root / "frontend/package.json"
package_version = json.loads(package_json.read_text())["version"]

# The native receiver's live allow-list controls which protocol it sends in the hello.
receiver = scenewire / "render-stream/receiver/receiver.gd"
allow_lists = re.findall(r'^\s*if not (\["\d+"(?:,\s*"\d+")*\])\.has\(protocol_text\):',
                         receiver.read_text(), re.MULTILINE)
if len(allow_lists) != 1:
    sys.exit(f"Cannot find a unique native live protocol allow-list in {receiver}")
print(json.dumps({
    "game": "sts2",
    "packId": "couch-seat",
    "packVersion": f"{package_version}+{sys.argv[3]}",
    "entry": "res://packs/couch-seat/entry.tscn",
    "coreApi": {"min": 1, "max": 1},
    "renderStream": [f"render-stream/{version}" for version in json.loads(allow_lists[0])],
    "settings": [],
    "publisher": {"id": "couch-coop", "name": "Couch Co-op"},
}))
PY
)"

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
node "$HERE/tests/inspect-pack.mjs" "$HERE/build/seat.pck" "$SCENEWIRE" > "$HERE/build/pack-files.json"

if [[ -z "${COUCH_PACK_SIGNING_KEY:-}" ]]; then
  (
    umask 077
    key_dir="$(dirname "$KEY")"
    mkdir -p "$key_dir"
    ignore="$key_dir/.gitignore"
    if [[ ! -e "$ignore" ]]; then
      printf '%s\n' '*' > "$ignore"
    elif [[ "$(tail -n 1 "$ignore")" != '*' ]]; then
      printf '\n%s\n' '*' >> "$ignore"
    fi
    if [[ -e "$KEY" ]]; then
      exit 0
    fi
    temporary_key="$(mktemp "$key_dir/.couch-pack-dev.XXXXXXXX")"
    trap 'rm -f "$temporary_key"' EXIT
    openssl genpkey -quiet -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$temporary_key"
    # Keep the first key if two builds both started without one.
    ln -T "$temporary_key" "$KEY" || [[ -f "$KEY" ]]
  )
fi
fingerprint="$(python3 "$SIGN_PACK" --pck "$HERE/build/seat.pck" --fields "$FIELDS" --key "$KEY" \
  --out "$HERE/build/client-pack")"
echo "publisher fingerprint: $fingerprint"
echo "client pack: $HERE/build/client-pack/manifest.json"
