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
COUCH_CLIENT="$(couchcoop_couch_client_root "$REPO_ROOT")"
SIGN_PACK="$COUCH_CLIENT/tools/sign-pack.py"
# shellcheck source=../scripts/lib/client-pack-godot.sh
source "$REPO_ROOT/scripts/lib/client-pack-godot.sh"
EDITOR="$(couch_pack_godot)"
couch_pack_godot_matches "$EDITOR" || { echo "non-mono Godot $COUCH_PACK_GODOT_VERSION required" >&2; exit 1; }
[[ -f "$SIGN_PACK" ]] || { echo 'Couch Client signing tool unavailable (set COUCHCOOP_COUCH_CLIENT_ROOT)' >&2; exit 1; }

# The app pins the release publisher ID to the release key, so a pack signed with any other key
# carries the development publisher ID instead of being refused as a key mismatch.
if [[ -n "${COUCH_PACK_SIGNING_KEY:-}" && -z "${COUCH_PACK_DEV_PUBLISHER:-}" ]]; then
  PUBLISHER='{"id":"couch-coop","name":"Couch Co-op"}'
else
  PUBLISHER='{"id":"couch-coop-dev","name":"Couch Co-op (development)"}'
fi

# The release packager builds in a workspace without .git and names the version itself.
if [[ -n "${COUCH_PACK_VERSION:-}" ]]; then
  PACK_VERSION="$COUCH_PACK_VERSION"
else
  PACK_VERSION="$(git -C "$REPO_ROOT" rev-parse --short HEAD)"
  TREE_STATUS="$(git -C "$REPO_ROOT" status --porcelain)"
  if [[ -n "$TREE_STATUS" ]]; then
    PACK_VERSION+=".dirty"
  fi
  PACK_VERSION="$(python3 - "$REPO_ROOT" "$PACK_VERSION" <<'PY'
import json, sys
from pathlib import Path

root = Path(sys.argv[1])
package_json = root / "package.json"
if not package_json.is_file():
    package_json = root / "frontend/package.json"
print(f'{json.loads(package_json.read_text())["version"]}+{sys.argv[2]}')
PY
)"
fi
mkdir -p "$HERE/build"
# Sign the same native settings snapshot that the pack reads for its fallback values.
FIELDS="$(python3 - "$HERE" "$REPO_ROOT/frontend/src/mirror/seatSettings.json" "$PACK_VERSION" "$PUBLISHER" <<'PY'
import json, shutil, sys
from pathlib import Path
here = Path(sys.argv[1])
stage = here / 'build/project'
if stage.exists():
    shutil.rmtree(stage)
stage.mkdir()
for name in ['project.godot', 'export_presets.cfg']:
    shutil.copy2(here / name, stage / name)
shutil.copytree(here / 'packs', stage / 'packs')

schema = json.loads(Path(sys.argv[2]).read_text())
settings = [item for item in schema["settings"] if "native" in item["platforms"]]
native_keys = {item["key"] for item in settings}
presets = []
for preset in schema["presets"]:
    values = {key: value for key, value in preset["values"].items() if key in native_keys}
    if values:
        presets.append({**preset, "values": values})
(stage / 'packs/couch-seat/seatSettings.json').write_text(json.dumps(settings, indent=2) + "\n")

print(json.dumps({
    "format": 3,
    "game": "sts2",
    "packId": "couch-seat",
    "packVersion": sys.argv[3],
    "entry": "res://packs/couch-seat/entry.tscn",
    "coreApi": {"min": 1, "max": 1},
    "renderStream": ["render-stream/24"],
    "settings": settings,
    "presets": presets,
    "publisher": json.loads(sys.argv[4]),
}))
PY
)"

run_editor() {
  local log="$1"
  shift
  if ! env -u DISPLAY -u WAYLAND_DISPLAY timeout 120 "$EDITOR" --headless --path "$HERE/build/project" "$@" > "$HERE/build/$log" 2>&1; then
    tail -50 "$HERE/build/$log" >&2
    return 1
  fi
  if grep -E 'SCRIPT ERROR:|Parse Error:|Failed to load script|ERROR:' "$HERE/build/$log"; then return 1; fi
}
run_editor import.log --import
run_editor export.log --export-pack Pack "$HERE/build/seat.pck"
node "$HERE/tests/inspect-pack.mjs" "$HERE/build/seat.pck" "$COUCH_CLIENT" > "$HERE/build/pack-files.json"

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
