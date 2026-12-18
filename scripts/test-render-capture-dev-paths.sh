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
  "$wire/packages/render-stream-client/scripts" "$wire/render-stream/"{capture,scripts/lib,rs-net,third_party/basis_universal}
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
  if [[ -e "$2/windows-toolchain" ]]; then
    mkdir -p "$2/bin"
    printf 'MZ\0GRC_EVIDENCE_DIR\0' > "$2/bin/render_stream_capture.dll"
    printf 'windows.x86_64 = "bin/render_stream_capture.dll"\n' > "$2/render_stream_capture.gdextension"
  else
    printf '\177ELF\0GRC_EVIDENCE_DIR\0' > "$2/librender_stream_capture.so"
    if [[ "$mode" == ON ]]; then printf 'perf-timeline.jsonl\0' >> "$2/librender_stream_capture.so"; fi
    printf 'linux.x86_64 = "build/librender_stream_capture.so"\n' > "$2/render_stream_capture.gdextension"
  fi
else
  [[ "$1" == -S && "$3" == -B ]]
  mkdir -p "$4"
  # Omitting the flag leaves the previous configure's mode cached.
  [[ -e "$4/cached-mode" ]] || printf 'ON\n' > "$4/cached-mode"
  for arg in "$@"; do
    case "$arg" in
      -DCMAKE_TOOLCHAIN_FILE=*) touch "$4/windows-toolchain" ;;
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
ln -s strip "$scratch/bin/llvm-strip"
printf 'fixture license\n' > "$scratch/LICENSE.TXT"
cat > "$wire/render-stream/scripts/lib/llvm-mingw.sh" <<'EOF'
llvm_mingw_ensure() { LLVM_MINGW_ROOT="${CMAKE%/bin/cmake}"; }
llvm_mingw_record() { printf '{}\n' > "$1"; }
EOF
printf 'pass\n' > "$wire/render-stream/scripts/w-imports.py"

touch "$wire/render-stream/"{capture/CMakeLists.txt,rs-net/Cargo.toml,third_party/basis_universal/README}
printf '/render-stream/capture/build/\n/render-stream/capture/build-windows/\n' > "$wire/.gitignore"
cat > "$wire/render-stream/scripts/build-rs-net.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
build="$COUCHCOOP_SCENEWIRE_ROOT/render-stream/capture/build"
case "$*" in
  '--no-test'|'--no-test --no-dev-paths')
    lib=librender_stream_net.so; magic=$'\177ELF'; shift ;;
  '--target windows'|'--target windows --no-dev-paths')
    build+=-windows; lib=rs-net/render_stream_net.dll; magic=MZ; shift 2 ;;
  *) exit 1 ;;
esac
[[ $# -eq 0 ]] || build+=/no-dev-paths
lib="$build/$lib"
mkdir -p "$(dirname "$lib")"
printf '%s\0live-cert-sha256\0' "$magic" > "$lib"
if [[ $# -eq 0 ]]; then printf 'wt-audio.json\0' >> "$lib"; fi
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
[[ "$(cat "$out/build-linux/cached-mode")" == ON ]]
[[ "$(cat "$out/build-linux/no-dev-paths/cached-mode")" == OFF ]]

windows_net="$out/windows/render_stream_net.dll"
"$couch/scripts/build-render-capture.sh" --target windows
cmp <(printf 'MZ\0live-cert-sha256\0wt-audio.json\0') "$windows_net"
# Leave the ON DLL in place so an OFF build copying from the ON path stages the wrong bytes.
"$couch/scripts/build-render-capture.sh" --target windows --no-dev-paths
cmp <(printf 'MZ\0live-cert-sha256\0') "$windows_net"
[[ "$(cat "$out/build-windows/cached-mode")" == ON ]]
[[ "$(cat "$out/build-windows/no-dev-paths/cached-mode")" == OFF ]]
echo 'render capture dev paths: 5 cases passed (Linux OFF build, default rebuild, default skip, and Windows ON/OFF staging)'
