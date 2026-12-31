#!/usr/bin/env bash
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd -P)"
out="${1:-$repo/client-guest/build/predictor.wasm}"
mkdir -p "$repo/.local"
evidence="$(mktemp -d "$repo/.local/predictor.XXXXXX")"
echo "Predictor evidence $evidence"
export COUCH_PREDICTION_TRACE="$evidence/oracle.json"
export COUCHCLIENT_ROOT="${COUCHCLIENT_ROOT:-$repo/../godot-couch-client}"
"$repo/scripts/build-client-guest.sh" "$out"
"$repo/scripts/build-client-guest.sh" "$evidence/repeat.wasm"
cmp "$out" "$evidence/repeat.wasm"
(
  cd "$repo/frontend"
  # Worktrees can share a read-only node_modules directory.
  mise exec -- npm test -- --config ../client-guest/trace/vitest.config.mjs --configLoader runner --no-cache
)
mise exec -- node "$repo/client-guest/replay.mjs" "$out" "$COUCH_PREDICTION_TRACE"
