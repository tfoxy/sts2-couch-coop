#!/usr/bin/env bash
# Test a built mod's two pages against the standalone C# session host.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[ -n "${RIG_EXEC_HELD:-}${STS2_HEAVY_REENTRY:-}" ] || STS2_HEAVY_REENTRY=1 exec "$root/scripts/heavy.sh" hosted-web --cpu 2 --mem 3500M -- bash "$0" "$@"
unset STS2_HEAVY_REENTRY DISPLAY WAYLAND_DISPLAY WAYLAND_SOCKET
payload="$(realpath "${1:?usage: test-hosted-web.sh <mod-directory> [chrome|firefox|webkit]...}")"
shift
if (($# == 0)); then set -- chrome firefox webkit; fi
cd "$root"
source scripts/lib/renderer-source-roots.sh
client="$(realpath "$(couchcoop_couch_client_root "$root")")"
rs="$(realpath "$(couchcoop_scenewire_root "$root")/render-stream")"
for file in frontend/index.html frontend/sw.js frontend-legacy/index.html frontend-legacy/app-boot; do
  [[ -s "$payload/$file" ]] || { echo "Missing $payload/$file" >&2; exit 1; }
done
mkdir -p .local
out="$(mktemp -d "$root/.local/hosted-web.XXXXXX")"
GS_RUN_DIR=""
cleanup() {
  if [[ -n "${GS_RUN_DIR:-}" ]]; then gs_teardown "$GS_RUN_DIR"; fi
  rm -rf "$out"
}
trap cleanup EXIT
git show v0.7.4:frontend/public/sw.js > "$out/old-sw.js"
git show v0.7.4:frontend/public/offline.html > "$out/old-offline.html"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=game.local' \
  -addext 'subjectAltName=DNS:game.local' -keyout "$out/key.pem" -out "$out/cert.pem" 2>/dev/null

# Linux Firefox needs X11 for WebGL 2. Only give it our private headless display.
GS_DISPLAY=""
if [[ " $* " == *" firefox "* ]]; then
  RS_DISPLAY_MODE=gamescope
  source "$rs/scripts/lib/gamescope.sh"
  gs_start 1280 800 "$out/display"
fi
LIBGL_ALWAYS_SOFTWARE=1 node tests/hosted-web.mjs "$payload" "$out" "$client" "$rs" "$GS_DISPLAY" "$@"
