#!/usr/bin/env bash
# Build the shared host library (godot-couch-client, host/) for one system into DIR, unless DIR already holds
# the build of the same sources.
#   usage: scripts/build-couch-host.sh --target linux|windows|macos --out DIR
# The sources are those of the checkout at COUCHCOOP_COUCH_CLIENT_ROOT, or ../godot-couch-client.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/renderer-source-roots.sh
source "$repo_root/scripts/lib/renderer-source-roots.sh"

usage() {
  echo 'usage: scripts/build-couch-host.sh --target linux|windows|macos --out DIR' >&2
  exit 2
}
target='' out=''
while [[ $# -gt 0 ]]; do
  case $1 in
    --target) target="${2:-}" ;;
    --out) out="${2:-}" ;;
    *) usage ;;
  esac
  shift 2 || usage
done
[[ -n $out ]] || usage
case $target in
  linux) library=libcouch_host.so ;;
  windows) library=couch_host.dll ;;
  macos) library=libcouch_host.dylib ;;
  *) usage ;;
esac

client_root="$(couchcoop_couch_client_root "$repo_root")"
[[ -f "$client_root/host/scripts/build.sh" ]] || {
  echo "build-couch-host: no host library sources at $client_root/host (set COUCHCOOP_COUCH_CLIENT_ROOT)" >&2
  exit 1
}
client_root="$(cd "$client_root" && pwd)" # the build runs from another folder

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$@"; else shasum -a 256 "$@"; fi
}
# Every source file, by content and by its path below host/, and this script, for its build flags.
stamp="$({
  sha256 < "$repo_root/scripts/build-couch-host.sh"
  cd "$client_root/host" && find . -type f -not -path '*/target/*' -print0 |
    LC_ALL=C sort -z | while IFS= read -r -d '' file; do sha256 "$file"; done
} | sha256 | cut -d' ' -f1)"

if [[ -s "$out/$library" && -f "$out/.stamp" && "$(cat "$out/.stamp")" == "$stamp" ]]; then
  exit 0
fi
rm -f "$out/.stamp"
if [[ $target == windows ]]; then
  # The client takes the pinned llvm-mingw from a Scenewire checkout. Name this one: its own guess needs a
  # .git beside the client, which a staged release snapshot does not have.
  export COUCHCLIENT_SCENEWIRE_ROOT="${COUCHCLIENT_SCENEWIRE_ROOT:-$(couchcoop_scenewire_root "$repo_root")}"
  if [[ -d "$COUCHCLIENT_SCENEWIRE_ROOT" ]]; then
    COUCHCLIENT_SCENEWIRE_ROOT="$(cd "$COUCHCLIENT_SCENEWIRE_ROOT" && pwd)"
  fi
fi
# Cargo output stays in this checkout: the library's checkout may be read-only and is shared.
export CODEX_ORCH_CARGO_TARGET="${CODEX_ORCH_CARGO_TARGET:-$repo_root/.local/cache/cargo-host}"
# The library ships, so the paths of the machine that built it stay out of it. The flags go in a cargo config
# file in the folder the build runs from, under cfg(all()): cargo adds those to the flags build.sh sets for a
# target, where RUSTFLAGS would replace them.
flags_dir="$repo_root/.local/cache/couch-host-flags"
mkdir -p "$out" "$flags_dir/.cargo"
out="$(cd "$out" && pwd)"
# The last matching prefix wins, so the home folder comes first.
python3 -I - "$HOME" "$repo_root" "$client_root" "${CARGO_HOME:-$HOME/.cargo}" \
  "$(rustc --print sysroot)" > "$flags_dir/.cargo/config.toml" <<'PY'
import json
import sys

home, repo, client, cargo, sysroot = sys.argv[1:]
prefixes = [(home, "/home"), (repo, "/couchcoop"), (client, "/couch-client"), (cargo, "/cargo"),
            (sysroot + "/lib/rustlib/src/rust", "/rust")]
flags = [f"--remap-path-prefix={path}={name}" for path, name in prefixes if len(path) > 1]
print("[target.'cfg(all())']\nrustflags = " + json.dumps(flags))
PY
(cd "$flags_dir" && bash "$client_root/host/scripts/build.sh" --target "$target" --out "$out")
[[ -s "$out/$library" ]] || { echo "build-couch-host: the build made no $out/$library" >&2; exit 1; }
# Ad-hoc signing, as the capture libraries have: the release check requires a signature in both slices.
if [[ $target == macos ]]; then
  codesign -s - --force "$out/$library"
  codesign --verify --strict "$out/$library"
fi
printf '%s\n' "$stamp" > "$out/.stamp"
