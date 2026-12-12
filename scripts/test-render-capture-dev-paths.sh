#!/usr/bin/env bash
# Exercise the real staging scripts with a CMake cache stub and a fake Scenewire checkout.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
mkdir -p "$repo_root/.local"
scratch="$(mktemp -d "$repo_root/.local/render-capture-dev-paths.XXXXXX")"
trap 'rm -rf "$scratch"' EXIT
couch="$scratch/couch"
wire="$scratch/scenewire"
core="$couch/.sts2/render-stream-client-web"
out="$scratch/capture"

unset COUCHCOOP_SKIP_RENDER_STREAM COUCHCOOP_RENDER_CAPTURE_CALIBRATION_SOURCE COUCHCOOP_STREAM_AUDIO
export RIG_EXEC_HELD=fixture COUCHCOOP_SCENEWIRE_ROOT="$wire" COUCHCOOP_RENDER_CAPTURE_OUT="$out"
export CMAKE="$scratch/bin/cmake" PATH="$scratch/bin:$PATH"
mkdir -p "$scratch/bin" "$core" "$couch/scripts/lib" "$couch/eng/render-capture/linux" \
  "$wire/packages/render-stream-client/scripts" "$wire/render-stream/"{capture,scripts,rs-net,third_party/basis_universal}
cp "$repo_root/scripts/"{build-render-capture.sh,build-render-stream.sh} "$couch/scripts/"
cp "$repo_root/scripts/lib/"{renderer-source-roots.sh,render-capture-stamp.sh} "$couch/scripts/lib/"
printf '{}\n' > "$couch/eng/render-capture/linux/fixture.json"
printf 'core\n' > "$core/rs_gsw_wasm_client.js"
printf 'core\n' > "$core/rs_gsw_wasm_bg.wasm"
printf '{"rs_core_tree":"0123456789ab"}\n' > "$core/build.json"
printf 'echo 0123456789ab\n' > "$wire/packages/render-stream-client/scripts/core-tree.sh"

cat > "$CMAKE" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == --build ]]; then
  mode="$(cat "$2/cached-mode")"
  printf '\177ELF\0GRC_EVIDENCE_DIR\0' > "$2/librender_stream_capture.so"
  if [[ "$mode" == ON ]]; then printf 'perf-timeline.jsonl\0' >> "$2/librender_stream_capture.so"; fi
  printf 'linux.x86_64 = "build/librender_stream_capture.so"\n' > "$2/render_stream_capture.gdextension"
else
  [[ "$1" == -S && "$3" == -B ]]
  mkdir -p "$4"
  # Omitting the flag leaves the previous configure's mode cached.
  [[ -e "$4/cached-mode" ]] || printf 'ON\n' > "$4/cached-mode"
  for arg in "$@"; do
    case "$arg" in
      -DSCENEWIRE_DEV_PATHS=*)
        printf '%s\n' "$arg" >> "$COUCHCOOP_RENDER_CAPTURE_OUT/configures"
        printf '%s\n' "${arg#*=}" > "$4/cached-mode" ;;
    esac
  done
fi
EOF
printf '#!/bin/sh\nexit 0\n' > "$scratch/bin/strip"
printf '#!/bin/sh\nprintf "Linux x86_64\\n"\n' > "$scratch/bin/uname"
chmod +x "$CMAKE" "$scratch/bin/strip" "$scratch/bin/uname"

touch "$wire/render-stream/"{capture/CMakeLists.txt,rs-net/Cargo.toml,third_party/basis_universal/README}
printf '/render-stream/capture/build/\n' > "$wire/.gitignore"
cat > "$wire/render-stream/scripts/build-rs-net.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
build="$COUCHCOOP_SCENEWIRE_ROOT/render-stream/capture/build"
mkdir -p "$build"
lib="$build/librender_stream_net.so"
printf '\177ELF\0live-cert-sha256\0' > "$lib"
case "$*" in
  '--no-test --no-dev-paths') ;;
  '--no-test') printf 'wt-audio.json\0' >> "$lib" ;;
  *) exit 1 ;;
esac
EOF
git -C "$wire" init -q
git -C "$wire" add -A
git -C "$wire" -c user.email=fixture@example.invalid -c user.name=fixture commit -qm fixture

capture="$out/linux/librender_stream_capture.so"
net="$out/linux/librender_stream_net.so"
summary="$("$couch/scripts/build-render-stream.sh" --no-dev-paths)"
jq -e '.core == "skipped" and .capture == "built"' <<<"$summary" >/dev/null
[[ "$(cat "$out/configures")" == '-DSCENEWIRE_DEV_PATHS=OFF' ]]
if grep -aFq 'perf-timeline.jsonl' "$capture" || grep -aFq 'wt-audio.json' "$net"; then
  echo 'OFF build produced a library with development markers' >&2
  exit 1
fi

summary="$("$couch/scripts/build-render-stream.sh")"
jq -e '.core == "skipped" and .capture == "built"' <<<"$summary" >/dev/null
expected_configures=$'-DSCENEWIRE_DEV_PATHS=OFF\n-DSCENEWIRE_DEV_PATHS=ON'
[[ "$(cat "$out/configures")" == "$expected_configures" ]]
grep -aFq 'perf-timeline.jsonl' "$capture"
grep -aFq 'wt-audio.json' "$net"

summary="$("$couch/scripts/build-render-stream.sh")"
jq -e '.core == "skipped" and .capture == "skipped"' <<<"$summary" >/dev/null
[[ "$(cat "$out/configures")" == "$expected_configures" ]]
echo 'render capture dev paths: 3 cases passed (OFF build, default rebuild, default skip)'
