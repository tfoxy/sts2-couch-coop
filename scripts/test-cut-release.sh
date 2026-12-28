#!/usr/bin/env bash
# Exercise sibling preflight and re-pinning with no network or release side effects.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
fixture="$scratch/couchcoop"
mkdir -p "$fixture/scripts" "$fixture/src/CouchCoop.Mod.Loader" "$scratch/bin"
cp "$repo_root/scripts/cut-release.sh" "$fixture/scripts/"
printf '{"version":"1.2.3"}\n' > "$fixture/src/CouchCoop.Mod.Loader/couchcoop.json"
printf '## [1.2.4] - 2026-01-01\n' > "$fixture/CHANGELOG.md"
printf 'echo "fixture changelog"\n' > "$fixture/scripts/collect-changelog.sh"
names=(spirectl godot-scenewire godot-scene-web godot-couch-client sts2-better-touch)
for name in "${names[@]}"; do
  mkdir -p "$scratch/$name/.git"
done
cat > "$scratch/pins.json" <<'JSON'
{"dependencies":{"spirectl":{"commit":"old"},"godot-scenewire":{"commit":"old"},"godot-scene-web":{"commit":"old"},"godot-couch-client":{"commit":"old"},"sts2-better-touch":{"commit":"old"}}}
JSON
cat > "$scratch/bin/git" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == -C ]]; then
  case "${2##*/}" in
    spirectl) digit=1 ;;
    godot-scenewire) digit=2 ;;
    godot-scene-web) digit=3 ;;
    godot-couch-client) digit=4 ;;
    sts2-better-touch) digit=5 ;;
    *) exit 88 ;;
  esac
  # godot-couch-client and sts2-better-touch use SHA-256 object ids.
  width=40
  [[ "${2##*/}" != godot-couch-client && "${2##*/}" != sts2-better-touch ]] || width=64
  if [[ "${*:3}" == 'fetch origin main --quiet' ]]; then
    [[ "${2##*/}" != "${FAILED_FETCH:-}" ]] || { echo 'fixture fetch failed' >&2; exit 1; }
    exit 0
  fi
  if [[ "${*:3}" == 'rev-parse refs/heads/main' ]]; then
    printf '%0*d\n' "$width" "$digit"
    exit 0
  fi
  if [[ "${*:3}" == 'rev-parse origin/main' ]]; then
    [[ "${2##*/}" != "${UNPUSHED:-}" ]] || digit=0
    printf '%0*d\n' "$width" "$digit"
    exit 0
  fi
fi
case "$*" in
  'status --porcelain -- .'*) exit 0 ;;
  'rev-parse -q --verify refs/tags/v1.2.4') exit 1 ;;
  'ls-remote --tags origin v1.2.4') exit 0 ;;
esac
echo "unexpected fixture git call: $*" >&2
exit 88
SH
printf '#!/usr/bin/env bash\necho "unexpected fixture gh call" >&2\nexit 88\n' > "$scratch/bin/gh"
chmod +x "$scratch/bin/git" "$scratch/bin/gh"
export PATH="$scratch/bin:$PATH"
printf 'fixture key\n' > "$scratch/pack.pem"
export COUCH_PACK_SIGNING_KEY="$scratch/pack.pem"
unset COUCH_PACK_DEV_PUBLISHER

run_reject() {
  local expected="$1"; shift
  cp "$scratch/pins.json" "$fixture/release-dependencies.json"
  if "$@" bash "$fixture/scripts/cut-release.sh" patch <<< n > "$scratch/run.log" 2>&1; then
    echo "test-cut-release: expected refusal: $expected" >&2
    exit 1
  fi
  if ! grep -Fq "$expected" "$scratch/run.log"; then
    cat "$scratch/run.log" >&2
    exit 1
  fi
}

for name in "${names[@]}"; do
  run_reject "Push $name's main branch before cutting a release." env UNPUSHED="$name"
  cmp "$scratch/pins.json" "$fixture/release-dependencies.json"
done
run_reject 'fixture fetch failed' env FAILED_FETCH=godot-scenewire
cmp "$scratch/pins.json" "$fixture/release-dependencies.json"

run_reject 'Aborted. CHANGELOG.md and release-dependencies.json may already hold this release' env
jq -e '.dependencies | [.spirectl.commit, .["godot-scenewire"].commit, .["godot-scene-web"].commit,
  .["godot-couch-client"].commit, .["sts2-better-touch"].commit] == [
  "0000000000000000000000000000000000000001",
  "0000000000000000000000000000000000000002",
  "0000000000000000000000000000000000000003",
  "0000000000000000000000000000000000000000000000000000000000000004",
  "0000000000000000000000000000000000000000000000000000000000000005"
]' "$fixture/release-dependencies.json" >/dev/null
mv "$scratch/godot-scene-web" "$scratch/scene-web-original"
ln -s godot-scenewire "$scratch/godot-scene-web"
run_reject 'godot-scenewire and godot-scene-web must be separate checkouts' env
cmp "$scratch/pins.json" "$fixture/release-dependencies.json"

run_reject 'COUCH_PACK_SIGNING_KEY must name the client pack release key file' env -u COUCH_PACK_SIGNING_KEY
cmp "$scratch/pins.json" "$fixture/release-dependencies.json"
run_reject 'COUCH_PACK_SIGNING_KEY must name the client pack release key file' env COUCH_PACK_SIGNING_KEY="$scratch/absent.pem"
cmp "$scratch/pins.json" "$fixture/release-dependencies.json"
run_reject 'unset COUCH_PACK_DEV_PUBLISHER to cut a release' env COUCH_PACK_DEV_PUBLISHER=1
cmp "$scratch/pins.json" "$fixture/release-dependencies.json"
echo 'test-cut-release: 11 cases passed'
