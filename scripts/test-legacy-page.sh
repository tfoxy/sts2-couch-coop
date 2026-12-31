#!/usr/bin/env bash
# The host's old-renderer page in a browser: today's /legacy/ page, and the page and public Website of v0.7.4,
# each for a seat and for watching the host directly. Every one must draw, and none may get a stream.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[ -n "${RIG_EXEC_HELD:-}${STS2_HEAVY_REENTRY:-}" ] || STS2_HEAVY_REENTRY=1 exec "$root/scripts/heavy.sh" legacy-page --cpu 2 --mem 3500M -- bash "$0" "$@"
unset STS2_HEAVY_REENTRY DISPLAY WAYLAND_DISPLAY WAYLAND_SOCKET
payload="$(realpath "${1:?usage: test-legacy-page.sh <mod-directory> [chrome|firefox|webkit]...}")"
shift
if (($# == 0)); then set -- chrome firefox webkit; fi
cd "$root"
source scripts/lib/renderer-source-roots.sh
client="$(realpath "$(couchcoop_couch_client_root "$root")")"
export COUCHCOOP_SCENEWIRE_ROOT="$(realpath "$(couchcoop_scenewire_root "$root")")"
export COUCHCOOP_SCENE_WEB_ROOT="$(realpath "$(couchcoop_scene_web_root "$root")")"
export COUCHCOOP_SPIRECTL_ROOT="$(realpath "${COUCHCOOP_SPIRECTL_ROOT:-$(couchcoop_main_sibling_root "$root" spirectl)}")"
[[ -s "$payload/frontend-legacy/index.html" && -s "$payload/frontend-legacy/app-boot" ]] || {
  echo "Missing $payload/frontend-legacy" >&2; exit 1; }

# The v0.7.4 page and Website, built once from the tag against today's sibling checkouts. The page holds its
# stream receiver and WebGL2 renderer: without them it would never ask for a stream, whatever the host said.
old="$root/.local/v0.7.4-page"
if [[ ! -f "$old/built" ]]; then
  rm -rf "$old"
  mkdir -p "$old/src"
  git archive v0.7.4 frontend scripts release-dependencies.json | tar -x -C "$old/src"
  rm -rf "$old/src/frontend/node_modules"
  ln -s "$(realpath frontend/node_modules)" "$old/src/frontend/node_modules"
  for build in msdf-generator rust-prototype render-stream-client; do bash "$old/src/scripts/build-$build.sh"; done
  (
    cd "$old/src/frontend"
    COUCHCOOP_FRONTEND_OUT_DIR="$old/page" npx vite build
    npx vite build --config vite.pages.config.ts
  )
  [[ -s "$old/page/app/render-stream/core-build" ]] || { echo 'The v0.7.4 page has no stream receiver' >&2; exit 1; }
  mv "$old/src/frontend/pages-dist" "$old/website"
  touch "$old/built"
fi

mkdir -p .local
out="$(mktemp -d "$root/.local/legacy-page.XXXXXX")"
GS_RUN_DIR=""
cleanup() {
  if [[ -n "${GS_RUN_DIR:-}" ]]; then gs_teardown "$GS_RUN_DIR"; fi
  rm -rf "$out"
}
trap cleanup EXIT
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=game.local' \
  -addext 'subjectAltName=DNS:game.local,DNS:sts2-couch.pages.dev' -keyout "$out/key.pem" -out "$out/cert.pem" 2>/dev/null

# Linux Firefox needs X11 for WebGL 2. Only give it our private headless display.
GS_DISPLAY=""
if [[ " $* " == *" firefox "* ]]; then
  RS_DISPLAY_MODE=gamescope
  source "$(couchcoop_scenewire_root "$root")/render-stream/scripts/lib/gamescope.sh"
  gs_start 1280 800 "$out/display"
fi
LIBGL_ALWAYS_SOFTWARE=1 node tests/legacy-page.mjs "$payload" "$out" "$old" "$client" "$GS_DISPLAY" "$@"
