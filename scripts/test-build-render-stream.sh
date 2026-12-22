#!/usr/bin/env bash
# Self-test for scripts/build-render-stream.sh: it builds the new renderer's parts only when stale, and deploys
# render-capture/ by rename. Synthetic: a throwaway copy of the script beside stub build scripts that count their
# runs, against a throwaway godot-scene-web git repo with the paths the stamps read. No cargo, no cmake, no game.
set -euo pipefail
# The copy under test inherits the caller's environment. An operator's capture output dir, calibration
# source or skip switch would aim the stub builds at a real capture build or skip what is being tested.
unset COUCHCOOP_RENDER_CAPTURE_OUT COUCHCOOP_RENDER_CAPTURE_CALIBRATION_SOURCE COUCHCOOP_SKIP_RENDER_STREAM

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib/renderer-source-roots.sh
source "$here/lib/renderer-source-roots.sh"
real_gsw="$(couchcoop_scenewire_root "$here/..")"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

couch="$tmp/couch"
gsw="$tmp/gsw"
payload="$tmp/payload"
mkdir -p "$couch/scripts/lib" "$couch/eng/render-capture/linux" "$couch/.sts2" "$payload"
cp "$here/build-render-stream.sh" "$couch/scripts/"
cp "$here/lib/render-capture-stamp.sh" "$here/lib/renderer-source-roots.sh" "$couch/scripts/lib/"
printf '{"calibration":1}\n' > "$couch/eng/render-capture/linux/megadot-4.5.1-m12-9a404dfe.json"
printf '{"calibration":14}\n' > "$couch/eng/render-capture/linux/megadot-4.5.1-m14-d5fc2677.json"
printf '{"source":1}\n' > "$couch/eng/render-capture/linux/megadot-4.5.1-m12-9a404dfe.source.json"

# Stubs: count the run, then write what the real script writes (the capture stub stamps exactly as the real one).
cat > "$couch/scripts/build-render-stream-client.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
echo core >> "$repo_root/runs"
out="$repo_root/.sts2/render-stream-client-web"; mkdir -p "$out"
printf 'glue\n' > "$out/rs_gsw_wasm_client.js"; printf 'wasm\n' > "$out/rs_gsw_wasm_bg.wasm"
printf '{"rs_core_tree":"%s"}\n' "$(bash "$COUCHCOOP_SCENEWIRE_ROOT/packages/render-stream-client/scripts/core-tree.sh" "$COUCHCOOP_SCENEWIRE_ROOT")" > "$out/build.json"
EOF
cat > "$couch/scripts/build-render-capture.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$repo_root/scripts/lib/render-capture-stamp.sh"
echo capture >> "$repo_root/runs"
out="$COUCHCOOP_RENDER_CAPTURE_OUT/linux"; mkdir -p "$out"
calibration="$(render_capture_calibration_source "$repo_root")"
stamp="$(render_capture_stamp "$COUCHCOOP_SCENEWIRE_ROOT" "$repo_root" "$calibration")"
for name in librender_stream_capture.so render_stream_capture.gdextension librender_stream_net.so; do
  printf '%s %s\n' "$name" "$stamp" > "$out/$name"
done
render_capture_stage_linux_records "$repo_root" "$out" "$calibration"
render_capture_stage_abi_tables "$COUCHCOOP_SCENEWIRE_ROOT" "$out"
printf '%s\n' "$stamp" > "$out/source-stamp"
EOF
chmod +x "$couch/scripts/"*.sh

# The GSW stand-in: the real core-tree.sh and every path either stamp reads.
mkdir -p "$gsw/packages/render-stream-client/scripts" "$gsw/render-stream/scripts"
cp "$real_gsw/packages/render-stream-client/scripts/core-tree.sh" "$gsw/packages/render-stream-client/scripts/"
for dir in render-stream/rs-core render-stream/web/gsw-rs packages/canvas-rs/rust-draw-list \
  packages/canvas-rs/rust-prototype render-stream/capture render-stream/third_party/basis_universal \
  render-stream/rs-net; do
  mkdir -p "$gsw/$dir"; printf 'src\n' > "$gsw/$dir/file.txt"
done
printf 'build\n' > "$gsw/render-stream/scripts/build-rs-net.sh"
git -C "$gsw" init -q
git -C "$gsw" -c user.email=t@t -c user.name=t add -A
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qm init

failures=0
run() { COUCHCOOP_SCENEWIRE_ROOT="$gsw" "$couch/scripts/build-render-stream.sh" --payload "$payload" "$@" 2>/dev/null; }
expect() {
  local label="$1" want_core="$2" want_capture="$3" want_replaced="$4" summary
  : > "$couch/runs"
  summary="$(run)"
  local core capture replaced
  core="$(jq -r .core <<<"$summary")"; capture="$(jq -r .capture <<<"$summary")"
  replaced="$(jq -r .payloadFilesReplaced <<<"$summary")"
  if [[ "$core" == "$want_core" && "$capture" == "$want_capture" && "$replaced" == "$want_replaced" ]] \
    && [[ "$(grep -c core "$couch/runs" || true)" == "$([[ $want_core == built ]] && echo 1 || echo 0)" ]] \
    && [[ "$(grep -c capture "$couch/runs" || true)" == "$([[ $want_capture == built ]] && echo 1 || echo 0)" ]]; then
    echo "ok   $label"
  else
    echo "FAIL $label: core=$core capture=$capture replaced=$replaced runs=$(tr '\n' ' ' < "$couch/runs")" >&2
    failures=$((failures + 1))
  fi
}

mkdir -p "$payload/render-capture"
for name in librender_stream_capture.so render_stream_capture.gdextension calibration librender_stream_net.so; do
  printf 'old\n' > "$payload/render-capture/$name"
done
expect "first run builds both and deploys all records" built built 5
expect "second run skips both and replaces nothing" skipped skipped 0
for name in librender_stream_capture.so render_stream_capture.gdextension calibration.megadot-4.5.1-m12-9a404dfe calibration.megadot-4.5.1-m14-d5fc2677 librender_stream_net.so; do
  [[ -s "$payload/render-capture/linux/$name" ]] || { echo "FAIL payload lacks render-capture/$name" >&2; failures=$((failures + 1)); }
done

for name in librender_stream_capture.so render_stream_capture.gdextension calibration librender_stream_net.so; do
  [[ ! -e "$payload/render-capture/$name" ]] || { echo "FAIL old flat file remains"; exit 1; }
done
mkdir -p "$couch/eng/render-capture/windows"
printf 'windows\n' > "$couch/eng/render-capture/windows/megadot-4.5.1-m12-e6ebf95c.json"
expect "Windows records do not invalidate the Linux stamp" skipped skipped 0

printf 'edit\n' >> "$gsw/render-stream/capture/file.txt"
# A rebuild from different sources changes the three built files; the calibration is copied unchanged.
expect "an uncommitted capture edit rebuilds the capture only" skipped built 3
expect "the same dirty content is fresh" skipped skipped 0
printf 'new\n' > "$gsw/render-stream/rs-net/new.rs"
expect "an untracked net-module file rebuilds the capture" skipped built 3
git -C "$gsw" -c user.email=t@t -c user.name=t add -A
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qm capture
expect "committing it changes the tree ids: rebuild" skipped built 3

printf 'edit\n' >> "$gsw/render-stream/rs-core/file.txt"
expect "a dirty core path rebuilds the core (a -dirty tree names no exact source)" built skipped 0
expect "and keeps rebuilding while dirty" built skipped 0
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qam core
expect "committed: core rebuilt once" built skipped 0
expect "then fresh" skipped skipped 0

printf '{"calibration":2}\n' > "$couch/eng/render-capture/linux/megadot-4.5.1-m15-1234abcd.json"
expect "an added Linux record rebuilds the capture" skipped built 4
printf '{"calibration":3}\n' > "$couch/eng/render-capture/linux/megadot-4.5.1-m12-9a404dfe.json"
expect "editing an older Linux record rebuilds the capture" skipped built 4
printf '{"source":2}\n' > "$couch/eng/render-capture/linux/megadot-4.5.1-m12-9a404dfe.source.json"
expect "Linux provenance changes invalidate the stamp" skipped built 3
rm "$couch/.sts2/render-capture/linux/calibration.megadot-4.5.1-m12-9a404dfe"
expect "a missing staged record rebuilds the capture" skipped built 0
rm "$couch/eng/render-capture/linux/megadot-4.5.1-m15-1234abcd.json"
expect "retiring a Linux record rebuilds the capture" skipped built 3
[[ ! -e "$payload/render-capture/linux/calibration.megadot-4.5.1-m15-1234abcd" && ! -e "$couch/.sts2/render-capture/linux/calibration.megadot-4.5.1-m15-1234abcd" ]] || {
  echo "FAIL retired Linux record remains"; exit 1;
}
[[ ! -e "$payload/render-capture/linux/calibration.megadot-4.5.1-m12-9a404dfe.source" && ! -e "$payload/render-capture/linux/calibration" ]] || {
  echo "FAIL provenance or legacy calibration was deployed"; exit 1;
}
printf '{"calibration":99}\n' > "$tmp/operator-record"
export COUCHCOOP_RENDER_CAPTURE_CALIBRATION_SOURCE="$tmp/operator-record"
expect "an extra operator source stages beside committed records" skipped built 4
unset COUCHCOOP_RENDER_CAPTURE_CALIBRATION_SOURCE
expect "removing the extra source retires its staged record" skipped built 3
[[ ! -e "$payload/render-capture/linux/calibration.0-operator" ]] || { echo "FAIL operator record remains"; exit 1; }

rm "$couch/.sts2/render-capture/linux/librender_stream_net.so"
expect "a missing staged file rebuilds the capture (same bytes: nothing to redeploy)" skipped built 0

# Godot ABI tables: optional in godot-scene-web, staged extensionless, deployed and retired like the records.
abi="$gsw/render-stream/calibration/abi"
mkdir -p "$abi"
printf '{"abi":1}\n' > "$abi/godot-4.5.1-rendering-server.json"
printf '{"audioAbi":1}\n' > "$abi/godot-4.5.1-audio-driver.json"
git -C "$gsw" add -A
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qm abi
expect "added rendering and audio ABI tables rebuild and deploy" skipped built 5
for seam in rendering-server audio-driver; do
  cmp -s "$abi/godot-4.5.1-$seam.json" "$payload/render-capture/linux/abi-table.godot-4.5.1-$seam" \
    && [[ ! -e "$payload/render-capture/linux/abi-table.godot-4.5.1-$seam.json" ]] || {
    echo "FAIL the $seam ABI table was not deployed extensionless"; exit 1;
  }
done
rm "$couch/.sts2/render-capture/linux/abi-table.godot-4.5.1-rendering-server"
expect "a missing staged ABI table rebuilds the capture" skipped built 0
rm "$couch/.sts2/render-capture/linux/abi-table.godot-4.5.1-audio-driver"
expect "a missing staged audio ABI table rebuilds the capture" skipped built 0
git -C "$gsw" rm -q -r "render-stream/calibration"
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qm "retire abi"
expect "retiring the ABI table rebuilds the capture" skipped built 3
[[ ! -e "$payload/render-capture/linux/abi-table.godot-4.5.1-rendering-server"
   && ! -e "$payload/render-capture/linux/abi-table.godot-4.5.1-audio-driver" ]] || {
  echo "FAIL retired ABI table remains in the payload"; exit 1;
}

ino_before="$(stat -c %i "$payload/render-capture/linux/librender_stream_capture.so")"
printf 'edit\n' >> "$gsw/render-stream/third_party/basis_universal/file.txt"
expect "a basis_universal edit rebuilds and redeploys" skipped built 3
ino_after="$(stat -c %i "$payload/render-capture/linux/librender_stream_capture.so")"
if [[ "$ino_before" == "$ino_after" ]]; then
  echo "FAIL a changed library was rewritten in place (a running seat would read the new bytes)" >&2
  failures=$((failures + 1))
else
  echo "ok   a changed library is replaced by rename, never rewritten in place"
fi

# The vendored ASTC encoder: absent from the checkout above, then added, edited and committed on its own.
astcenc="$gsw/render-stream/third_party/astcenc"
mkdir -p "$astcenc"
printf 'encoder\n' > "$astcenc/astcenc_entry.cpp"
expect "an added astcenc tree rebuilds the capture" skipped built 3
git -C "$gsw" add -A
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qm astcenc
expect "committing astcenc rebuilds the capture" skipped built 3
expect "then fresh with astcenc" skipped skipped 0
printf 'edit\n' >> "$astcenc/astcenc_entry.cpp"
expect "an uncommitted astcenc-only edit rebuilds the capture only" skipped built 3
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qam "astcenc edit"
expect "a committed astcenc-only edit rebuilds the capture only" skipped built 3
expect "then fresh again" skipped skipped 0

mkdir -p "$gsw/render-stream/scripts/lib"
printf 'pin\n' > "$gsw/render-stream/scripts/lib/llvm-mingw.sh"
printf 'imports\n' > "$gsw/render-stream/scripts/w-imports.py"
git -C "$gsw" add -A
git -C "$gsw" -c user.email=t@t -c user.name=t commit -qm windows
source "$couch/scripts/lib/render-capture-stamp.sh"
calibration="$(render_capture_calibration_source "$couch")"
windows_stamp() { render_capture_stamp "$gsw" "$couch" "$calibration" windows; }
linux_stamp() { render_capture_stamp "$gsw" "$couch" "$calibration" linux; }
for input in "$couch/eng/render-capture/windows/megadot-4.5.1-m12-e6ebf95c.json" \
  "$gsw/render-stream/scripts/lib/llvm-mingw.sh" \
  "$gsw/render-stream/scripts/w-imports.py"; do
  before_windows="$(windows_stamp)"; before_linux="$(linux_stamp)"
  printf 'changed\n' >> "$input"
  [[ "$(windows_stamp)" != "$before_windows" && "$(linux_stamp)" == "$before_linux" ]] || {
    echo "FAIL target-specific stamp input: $input"; exit 1;
  }
  echo "ok   Windows-only stamp input: $(basename "$input")"
done

: > "$couch/runs"
skipped="$(COUCHCOOP_SKIP_RENDER_STREAM=1 COUCHCOOP_SCENEWIRE_ROOT="$gsw" "$couch/scripts/build-render-stream.sh" --payload "$payload" 2>/dev/null)"
if [[ "$(jq -r .renderStream <<<"$skipped")" == skipped && ! -s "$couch/runs" ]]; then
  echo "ok   COUCHCOOP_SKIP_RENDER_STREAM=1 builds nothing"
else
  echo "FAIL COUCHCOOP_SKIP_RENDER_STREAM=1: $skipped" >&2
  failures=$((failures + 1))
fi

# Exercise the client build wrapper against both current and legacy builders.
cp "$here/build-render-stream-client.sh" "$couch/scripts/"
cat > "$gsw/packages/render-stream-client/scripts/build-web.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
out="$GSW_RENDER_STREAM_CLIENT_OUT"
mkdir -p "$out"
for name in rs_gsw_wasm_client.js rs_gsw_wasm_bg.wasm build.json basis_transcoder.wasm basis-worker.js; do
  [[ "$name" == "${OMIT_ASSET:-}" ]] || printf 'fixture\n' > "$out/$name"
done
EOF
expect_client_build() {
  local omitted="$1" want_exit="$2" needle="$3" result=0
  rm -rf "$couch/.sts2/render-stream-client-web"
  OMIT_ASSET="$omitted" COUCHCOOP_SCENEWIRE_ROOT="$gsw" bash "$couch/scripts/build-render-stream-client.sh" \
    > "$tmp/client.log" 2>&1 || result=$?
  if [[ "$result" == "$want_exit" ]] && {
    if [[ -n "$needle" ]]; then grep -Fq "$needle" "$tmp/client.log"; else [[ ! -s "$tmp/client.log" ]]; fi
  }; then
    echo "ok   client build (omitted: ${omitted:-none})"
  else
    echo "FAIL client build (omitted: ${omitted:-none}, exit: $result)" >&2
    cat "$tmp/client.log" >&2
    failures=$((failures + 1))
  fi
}
expect_client_build "" 0 ""
expect_client_build basis_transcoder.wasm 0 ""
expect_client_build rs_gsw_wasm_bg.wasm 1 'client build did not produce'

if (( failures > 0 )); then
  echo "test-build-render-stream: $failures failure(s)" >&2
  exit 1
fi
echo "test-build-render-stream: ok"
