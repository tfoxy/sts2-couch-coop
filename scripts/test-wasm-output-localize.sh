#!/usr/bin/env bash
# Hermetic check: a worktree whose generated wasm output dirs are links to the main checkout's (as
# scripts/create-worktree.sh makes them) must build into its OWN dir, never through the link. Copies the
# three wrappers into a fixture checkout and runs them against stub producers; no cargo, no network.
set -uo pipefail
export RIG_EXEC_HELD=fixture
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

pass=0; fail=0
check() {
  local desc="$1"; shift
  if "$@" >/dev/null 2>&1; then pass=$((pass+1))
  else fail=$((fail+1)); printf 'FAIL  %s\n' "$desc" >&2; fi
}

tmp="$(mktemp -d)" || exit 1
trap 'rm -rf "$tmp"' EXIT
main="$tmp/main"
worktree="$tmp/worktree"
scenewire="$tmp/scenewire"
scene_web="$tmp/scene-web"
mkdir -p "$worktree/scripts/lib" "$worktree/.sts2"
cp "$repo_root/scripts/lib/renderer-source-roots.sh" "$worktree/scripts/lib/"

# stub_producer <path> <out var> <file>...: writes "branch <file>" into the dir the wrapper hands it.
stub_producer() {
  local path="$1" var="$2"; shift 2
  mkdir -p "$(dirname "$path")"
  {
    printf '#!/usr/bin/env bash\nset -euo pipefail\nmkdir -p "$%s"\n' "$var"
    for file in "$@"; do printf 'printf "branch %s\\n" > "$%s/%s"\n' "$file" "$var" "$file"; done
  } > "$path"
}
stub_producer "$scene_web/packages/canvas/msdf-generator/scripts/build-web.sh" GSW_MSDF_GENERATOR_OUT \
  msdf_generator.js msdf_generator_bg.wasm
stub_producer "$scenewire/packages/canvas-rs/rust-prototype/scripts/build-web.sh" GSW_RUST_PROTOTYPE_OUT \
  rust_prototype.js rust_prototype_bg.wasm
stub_producer "$scenewire/packages/render-stream-client/scripts/build-web.sh" GSW_RENDER_STREAM_CLIENT_OUT \
  rs_gsw_wasm_client.js rs_gsw_wasm_bg.wasm build.json basis_transcoder.wasm basis-worker.js

# wrapper:output dir:a file the producer writes
cases=(
  "build-msdf-generator:msdf-generator-web:msdf_generator_bg.wasm"
  "build-rust-prototype:rust-prototype-web:rust_prototype_bg.wasm"
  "build-render-stream-client:render-stream-client-web:rs_gsw_wasm_bg.wasm"
)
for entry in "${cases[@]}"; do
  IFS=: read -r wrapper dir produced <<<"$entry"
  cp "$repo_root/scripts/$wrapper.sh" "$worktree/scripts/"
  mkdir -p "$main/.sts2/$dir"
  printf 'main %s\n' "$produced" > "$main/.sts2/$dir/$produced"
  printf 'main only\n' > "$main/.sts2/$dir/cached.fixture"
  ln -s "../../main/.sts2/$dir" "$worktree/.sts2/$dir"
  before="$(cd "$main/.sts2/$dir" && sha256sum -- * | sort)"

  env -u COUCHCOOP_GSW_ROOT COUCHCOOP_SCENEWIRE_ROOT="$scenewire" COUCHCOOP_SCENE_WEB_ROOT="$scene_web" \
    bash "$worktree/scripts/$wrapper.sh" > "$tmp/$wrapper.log" 2>&1
  check "$wrapper succeeds" test "$?" -eq 0
  check "$wrapper leaves the main checkout's files byte-identical" \
    test "$before" = "$(cd "$main/.sts2/$dir" && sha256sum -- * | sort)"
  check "$wrapper leaves no new file in the main checkout" test "$(ls "$main/.sts2/$dir" | wc -l)" -eq 2
  check "$wrapper makes the worktree dir real" test ! -L "$worktree/.sts2/$dir" -a -d "$worktree/.sts2/$dir"
  check "$wrapper writes the new output into the worktree" \
    grep -qxF "branch $produced" "$worktree/.sts2/$dir/$produced"
  check "$wrapper keeps the files it copied from the link" test -f "$worktree/.sts2/$dir/cached.fixture"
  check "$wrapper leaves no staging dir" test -z "$(find "$worktree/.sts2" -maxdepth 1 -name '*.localize.*')"

  # A second build in an already-local dir is an ordinary in-place build.
  env -u COUCHCOOP_GSW_ROOT COUCHCOOP_SCENEWIRE_ROOT="$scenewire" COUCHCOOP_SCENE_WEB_ROOT="$scene_web" \
    bash "$worktree/scripts/$wrapper.sh" > "$tmp/$wrapper.log" 2>&1
  check "$wrapper rebuilds in the local dir" test "$?" -eq 0 -a ! -L "$worktree/.sts2/$dir"
done

printf 'wasm-output-localize: %d passed, %d failed\n' "$pass" "$fail"
[[ "$fail" -eq 0 ]]
