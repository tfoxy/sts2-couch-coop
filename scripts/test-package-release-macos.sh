#!/usr/bin/env bash
# Exercise the release/snapshot macOS requirement before any build or network access.
set -euo pipefail
export RIG_EXEC_HELD=fixture
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
mkdir -p "$scratch/couch/scripts/lib" "$scratch/bin"
cp "$repo_root/scripts/package-release.sh" "$scratch/couch/scripts/"
cp "$repo_root/scripts/lib/release-"*.sh "$repo_root/scripts/lib/renderer-source-roots.sh" \
  "$repo_root/scripts/lib/client-pack.sh" "$scratch/couch/scripts/lib/"
cat > "$scratch/bin/git" <<'SH'
#!/usr/bin/env bash
# Stop after the macOS preflight, before packaging begins.
printf 'dirty fixture\n'
SH
chmod +x "$scratch/bin/git"
run_reject() {
  local label="$1" needle="$2"; shift 2
  if PATH="$scratch/bin:$PATH" "$@" > "$scratch/$label.log" 2>&1; then
    echo "FAIL: accepted $label" >&2; exit 1
  fi
  grep -Fq "$needle" "$scratch/$label.log"
}
export COUCHCOOP_MACOS_CAPTURE_DIR=
export COUCHCOOP_RELEASE_STAGED=0
run_reject release 'releases require COUCHCOOP_MACOS_CAPTURE_DIR' bash "$scratch/couch/scripts/package-release.sh"
run_reject snapshot 'snapshot omits render-capture/macos/' bash "$scratch/couch/scripts/package-release.sh" --snapshot
export COUCHCOOP_MACOS_CAPTURE_DIR="$scratch/bundle"
mkdir -p "$COUCHCOOP_MACOS_CAPTURE_DIR"
run_reject incomplete 'missing macOS capture file' bash "$scratch/couch/scripts/package-release.sh" --snapshot
bash "$repo_root/scripts/test-build-render-capture-macos.sh" --fixture "$COUCHCOOP_MACOS_CAPTURE_DIR"
# The macOS host library and its licences travel in the same directory.
run_reject no-host-library 'missing macOS capture file: libcouch_host.dylib' bash "$scratch/couch/scripts/package-release.sh" --snapshot
python3 -I "$repo_root/scripts/lib/couch-host-fixture.py" macos "$COUCHCOOP_MACOS_CAPTURE_DIR"
run_reject no-host-licences 'missing macOS capture file: couch_host-THIRD_PARTY_LICENSES.txt' \
  bash "$scratch/couch/scripts/package-release.sh" --snapshot
printf 'fixture licences\n' > "$COUCHCOOP_MACOS_CAPTURE_DIR/couch_host-THIRD_PARTY_LICENSES.txt"
run_reject complete 'requires a clean working tree' bash "$scratch/couch/scripts/package-release.sh"
! grep -q 'omits render-capture/macos/' "$scratch/complete.log"
# Past the clean-tree check, a release needs the pack release key and the release publisher.
mkdir -p "$scratch/clean-bin"
printf '#!/usr/bin/env bash\n' > "$scratch/clean-bin/git"
chmod +x "$scratch/clean-bin/git"
run_reject_clean() {
  local label="$1" needle="$2"; shift 2
  if PATH="$scratch/clean-bin:$PATH" "$@" > "$scratch/$label.log" 2>&1; then
    echo "FAIL: accepted $label" >&2; exit 1
  fi
  grep -Fq "$needle" "$scratch/$label.log"
}
run_reject_clean no-pack-key 'releases require COUCH_PACK_SIGNING_KEY' \
  env -u COUCH_PACK_SIGNING_KEY bash "$scratch/couch/scripts/package-release.sh"
run_reject_clean missing-pack-key 'releases require COUCH_PACK_SIGNING_KEY' \
  env COUCH_PACK_SIGNING_KEY="$scratch/absent.pem" bash "$scratch/couch/scripts/package-release.sh"
printf 'fixture key\n' > "$scratch/pack.pem"
run_reject_clean dev-publisher 'unset COUCH_PACK_DEV_PUBLISHER' \
  env COUCH_PACK_SIGNING_KEY="$scratch/pack.pem" COUCH_PACK_DEV_PUBLISHER=1 \
  bash "$scratch/couch/scripts/package-release.sh"
run_reject_clean snapshot-no-key-check 'no STS2 reference lane' \
  env -u COUCH_PACK_SIGNING_KEY bash "$scratch/couch/scripts/package-release.sh" --snapshot
! grep -q 'COUCH_PACK_SIGNING_KEY' "$scratch/snapshot-no-key-check.log"
# Stage the snapshot sources from a linked worktree whose HEAD differs from the default sibling.
awk '/^  for name in .*sibling_repos/ { selected = 1 }
  selected { print }
  selected && /^  done$/ { exit }
' "$repo_root/scripts/package-release.sh" > "$scratch/snapshot-siblings.sh"
git init -q "$scratch/godot-scenewire"
git -C "$scratch/godot-scenewire" -c user.name=fixture -c user.email=fixture@example.invalid \
  commit -qm default --allow-empty
git -C "$scratch/godot-scenewire" worktree add -qb selected "$scratch/scenewire-worktree"
git -C "$scratch/scenewire-worktree" -c user.name=fixture -c user.email=fixture@example.invalid \
  commit -qm selected --allow-empty
(
  source "$repo_root/scripts/lib/renderer-source-roots.sh"
  repo_root="$scratch/couch"
  source_parent="$scratch/snapshot-sources"
  mkdir -p "$source_parent"
  export COUCHCOOP_SCENEWIRE_ROOT="$scratch/scenewire-worktree"
  snapshot=1
  staged_sibling_repos=(godot-scenewire)
  source "$scratch/snapshot-siblings.sh"
  [[ "$sibling_commit_godot_scenewire" == "$(git -C "$COUCHCOOP_SCENEWIRE_ROOT" rev-parse HEAD)" ]] || {
    echo 'snapshot sourced the wrong Scenewire commit' >&2; exit 1;
  }
)
# Execute the packaging licence step with a recorder instead of Cargo or Python.
awk '
  /^# The net module statically links its crates/ { selected = 1; next }
  selected && /^$/ { exit }
  selected { print }
' "$repo_root/scripts/package-release.sh" > "$scratch/net-licenses.sh"
python3() { printf '%s\n' "$@" > "$scratch/license-args"; }
source_parent="$scratch/sources"
sed -n '/^export COUCHCOOP_SCENE_WEB_ROOT=/,/^export COUCHCLIENT_SCENEWIRE_ROOT=/p' \
  "$repo_root/scripts/package-release.sh" > "$scratch/renderer-roots.sh"
source "$scratch/renderer-roots.sh"
[[ "$COUCHCOOP_SCENE_WEB_ROOT" == "$source_parent/godot-scene-web" ]]
[[ "$COUCHCOOP_SCENEWIRE_ROOT" == "$source_parent/godot-scenewire" ]]
[[ "$COUCHCOOP_COUCH_CLIENT_ROOT" == "$source_parent/godot-couch-client" ]]
[[ "$COUCHCLIENT_SCENEWIRE_ROOT" == "$source_parent/godot-scenewire" ]]
license_dir="$scratch/licenses"
macos_capture_dir=
source "$scratch/net-licenses.sh"
[[ "$(wc -l < "$scratch/license-args")" -eq 3 ]]
grep -Fxq "$COUCHCOOP_SCENEWIRE_ROOT" "$scratch/license-args"
! grep -Fxq -- --macos "$scratch/license-args"
macos_capture_dir="$scratch/bundle"
source "$scratch/net-licenses.sh"
[[ "$(wc -l < "$scratch/license-args")" -eq 4 ]]
grep -Fxq -- --macos "$scratch/license-args"
# Run only the capture packaging section with fixture builders, never the packager itself.
awk '/^capture_targets=\(linux windows\)/ { selected = 1 }
  selected && /^\[\[ -s .*render-stream-client-web/ { exit }
  selected { print }
' "$repo_root/scripts/package-release.sh" > "$scratch/captures.sh"
cat > "$scratch/couch/scripts/build-render-capture.sh" <<'SHBUILD'
#!/usr/bin/env bash
set -euo pipefail
target="$2"
printf '%s audio=%s\n' "$*" "${COUCHCOOP_STREAM_AUDIO:-}" >> "$COUCHCOOP_SCENEWIRE_ROOT/builds"
[[ "$*" == *--fmod-only ]] || exit 0
[[ "$target" != "${FMOD_FAIL_TARGET:-}" ]] || exit 1
[[ "$target" != "${FMOD_MISSING_TARGET:-}" ]] || exit 0
out="$(dirname "$0")/../.sts2/render-capture/$target"
mkdir -p "$out"
case "$target" in
  linux) printf 'module\n' > "$out/libgrc_fmod.so" ;;
  windows) printf 'module\n' > "$out/grc_fmod.dll" ;;
  macos) [[ -s "$4/libgrc_fmod.dylib" ]] || { echo 'render capture: macos bundle is missing libgrc_fmod.dylib' >&2; exit 1; }
         cp "$4/libgrc_fmod.dylib" "$out/" ;;
esac
SHBUILD
chmod +x "$scratch/couch/scripts/build-render-capture.sh"
mkdir -p "$source_parent/godot-scenewire/render-stream/scripts/lib"
cat > "$source_parent/godot-scenewire/render-stream/scripts/lib/llvm-mingw.sh" <<'SHMINGW'
llvm_mingw_ensure() { export LLVM_MINGW_ROOT="$source_parent/toolchain"; }
SHMINGW
cat > "$source_parent/godot-scenewire/render-stream/scripts/w-imports.py" <<'PYIMPORT'
import os
from pathlib import Path
import sys
assert sys.argv[1:5] == ["--objdump", os.environ["LLVM_MINGW_ROOT"] + "/bin/llvm-objdump",
                         "--expect-exports", "grc_fmod_get_v1"]
assert Path(sys.argv[5]).name == "grc_fmod.dll" and Path(sys.argv[5]).is_file()
Path(__file__).parents[2].joinpath("import-check").write_text(sys.argv[5])
if os.environ.get("FMOD_IMPORT_FAIL") == "1":
    sys.exit("fixture import failure")
PYIMPORT
cat > "$source_parent/godot-scenewire/render-stream/scripts/check-fmod-licence.sh" <<'SHCHECK'
#!/usr/bin/env bash
set -euo pipefail
[[ "$1" == --root && "$3" == --lib && -s "$4" ]]
printf '%s\n' "$*" > "$2/licence-check"
[[ "${FMOD_LICENCE_FAIL:-0}" == 0 ]] || { echo "fixture licence failure" >&2; exit 1; }
SHCHECK
run_captures() {
  # A local opt-in must not turn the explicitly optional macOS release module into a requirement.
  COUCHCOOP_STREAM_AUDIO=gsw bash -euo pipefail -c \
    'repo_root="$1"; source_parent="$2"; macos_capture_dir="$3"; source "$4"' \
    fixture "$scratch/couch" "$source_parent" "$scratch/bundle" "$scratch/captures.sh"
}
# Stale output must not make an absent macOS bundle module ship.
mkdir -p "$scratch/couch/.sts2/render-capture/macos"
printf 'stale\n' > "$scratch/couch/.sts2/render-capture/macos/libgrc_fmod.dylib"
run_captures > "$scratch/captures.log" 2>&1
grep -Fxq 'package-release: macos bundle has no libgrc_fmod.dylib; the macOS seat falls back to the legacy audio path' "$scratch/captures.log"
[[ ! -e "$scratch/couch/.sts2/render-capture/macos/libgrc_fmod.dylib" ]]
grep -Fxq -- '--target linux --fmod-only audio=gsw' "$source_parent/godot-scenewire/builds"
grep -Fxq -- '--target windows --fmod-only audio=gsw' "$source_parent/godot-scenewire/builds"
grep -Fq -- '--lib ' "$source_parent/godot-scenewire/licence-check"
grep -Fq '/render-capture/windows/grc_fmod.dll' "$source_parent/godot-scenewire/import-check"
printf 'macos module\n' > "$scratch/bundle/libgrc_fmod.dylib"
run_captures > "$scratch/captures-present.log" 2>&1
cmp "$scratch/bundle/libgrc_fmod.dylib" "$scratch/couch/.sts2/render-capture/macos/libgrc_fmod.dylib"
! grep -Fq 'falls back' "$scratch/captures-present.log"
export scratch source_parent
for target in linux windows; do
  run_reject "fmod-$target-fails" "package-release: $target FMOD host module build failed" env FMOD_FAIL_TARGET="$target" \
    bash -euo pipefail -c "$(declare -f run_captures); run_captures"
  rm -rf "$scratch/couch/.sts2/render-capture/$target"
  run_reject "fmod-$target-missing" "package-release: $target FMOD host module is missing" env FMOD_MISSING_TARGET="$target" \
    bash -euo pipefail -c "$(declare -f run_captures); run_captures"
done
run_reject fmod-licence 'fixture licence failure' env FMOD_LICENCE_FAIL=1 \
  bash -euo pipefail -c "$(declare -f run_captures); run_captures"
run_reject fmod-import 'package-release: windows FMOD host module import check failed' env FMOD_IMPORT_FAIL=1 \
  bash -euo pipefail -c "$(declare -f run_captures); run_captures"
grep -Fq 'fixture import failure' "$scratch/fmod-import.log"
run_captures >/dev/null
# Once the Scenewire checkout ships the module's builder, a macOS bundle without the module fails closed.
fmod_builder="$source_parent/godot-scenewire/render-stream/scripts/build-fmod-bundle.sh"
printf '#!/usr/bin/env bash\n' > "$fmod_builder"
mv "$scratch/bundle/libgrc_fmod.dylib" "$scratch/libgrc_fmod.dylib.kept"
run_reject fmod-macos-required 'macos bundle is missing libgrc_fmod.dylib' \
  bash -euo pipefail -c "$(declare -f run_captures); run_captures"
! grep -Fq 'falls back' "$scratch/fmod-macos-required.log"
mv "$scratch/libgrc_fmod.dylib.kept" "$scratch/bundle/libgrc_fmod.dylib"
run_captures >/dev/null
cmp "$scratch/bundle/libgrc_fmod.dylib" "$scratch/couch/.sts2/render-capture/macos/libgrc_fmod.dylib"
rm "$fmod_builder"
# The staging loop must copy the module but leave its build metadata behind.
awk '/^for target in "\$\{capture_targets\[@\]\}"/ { selected = 1 }
  selected && /^$/ { exit }
  selected { print }
' "$repo_root/scripts/package-release.sh" > "$scratch/stage.sh"
repo_root_original="$repo_root"
repo_root="$scratch/couch"
payload_dir="$scratch/payload"
capture_targets=(linux windows macos)
for target in "${capture_targets[@]}"; do
  mkdir -p "$repo_root/.sts2/render-capture/$target"
  for file in source-stamp source-stamp-fmod build-info.txt build-info-fmod.txt; do
    printf 'metadata\n' > "$repo_root/.sts2/render-capture/$target/$file"
  done
done
source "$scratch/stage.sh"
[[ "$(find "$payload_dir/render-capture" -type f | wc -l)" -eq 3 ]]
repo_root="$repo_root_original"
# The notice comes from the upstream paragraph, and missing text fails closed.
awk '/^# The host module.s licence paragraph/ { selected = 1; next }
  selected && /^cp / { exit }
  selected { print }
' "$repo_root/scripts/package-release.sh" > "$scratch/notice.sh"
capture_license_source="$source_parent/godot-scenewire/render-stream"
mkdir -p "$capture_license_source/fmod" "$license_dir/render-capture"
printf '# Host module\n\nGSW does not include or license FMOD. Fixture text.\nSecond line.\n\nNot part of the notice.\n' > "$capture_license_source/fmod/README.md"
source "$scratch/notice.sh"
printf 'GSW does not include or license FMOD. Fixture text.\nSecond line.\n' > "$scratch/expected-notice"
cmp "$scratch/expected-notice" "$license_dir/render-capture/grc_fmod-NOTICE.txt"
printf '# Host module\n\nScenewire does not include or license FMOD. Fixture text.\nSecond line.\n\nNot part of the notice.\n' > "$capture_license_source/fmod/README.md"
source "$scratch/notice.sh"
printf 'Scenewire does not include or license FMOD. Fixture text.\nSecond line.\n' > "$scratch/expected-notice"
cmp "$scratch/expected-notice" "$license_dir/render-capture/grc_fmod-NOTICE.txt"
printf '# No licence paragraph\n' > "$capture_license_source/fmod/README.md"
run_reject missing-notice 'licence paragraph is missing' bash -euo pipefail -c \
  'capture_license_source="$1"; license_dir="$2"; source "$3"' \
  fixture "$capture_license_source" "$license_dir" "$scratch/notice.sh"

# Each sibling must ship its own licence and notice.
awk '/^sibling_repos=/ { print }
  /^for name in / { selected = 1; loop = "" }
  selected { loop = loop $0 "\n" }
  selected && /^done$/ {
    if (loop ~ /cp .*\/NOTICE/) printf "%s", loop
    selected = 0
  }
' "$repo_root/scripts/package-release.sh" > "$scratch/sibling-licenses.sh"
for name in spirectl godot-scenewire godot-scene-web godot-couch-client; do
  mkdir -p "$source_parent/$name"
  printf '%s licence\n' "$name" > "$source_parent/$name/LICENSE"
  printf '%s notice\n' "$name" > "$source_parent/$name/NOTICE"
done
source "$scratch/sibling-licenses.sh"
for name in spirectl godot-scenewire godot-scene-web godot-couch-client; do
  cmp "$source_parent/$name/LICENSE" "$license_dir/$name-LICENSE"
  cmp "$source_parent/$name/NOTICE" "$license_dir/$name-NOTICE"
done

# A client commit missing either builder stops the release before any build.
sed -n '/^  \[\[ -[fx] "\$source_parent\/godot-couch-client\//,/^  }$/p' \
  "$repo_root/scripts/package-release.sh" > "$scratch/host-sources.sh"
check_host_sources() {
  bash -euo pipefail -c 'source_parent="$1"; sibling_commit_godot_couch_client=fixture; source "$2"' \
    fixture "$source_parent" "$scratch/host-sources.sh"
}
run_reject no-host-sources 'has no host/, the shared host library' check_host_sources
mkdir -p "$source_parent/godot-couch-client/host/scripts"
printf '#!/usr/bin/env bash\n' > "$source_parent/godot-couch-client/host/scripts/build.sh"
run_reject no-dialog-sources 'has no host/scripts/build-ui.py, the shared host dialog' check_host_sources
printf '# fixture\n' > "$source_parent/godot-couch-client/host/scripts/build-ui.py"
run_reject no-web-sources 'scripts/build-hosted-web.sh' check_host_sources
mkdir -p "$COUCHCOOP_COUCH_CLIENT_ROOT/scripts" "$COUCHCOOP_COUCH_CLIENT_ROOT/web"
cat > "$COUCHCOOP_COUCH_CLIENT_ROOT/scripts/build-hosted-web.sh" <<'SHWEB'
#!/usr/bin/env bash
set -eu
[[ "$COUCHCLIENT_SCENEWIRE_ROOT" == "$COUCHCOOP_SCENEWIRE_ROOT" ]]
mkdir -p "$1"
pnpm --dir web exec vite > "$1/index.html"
SHWEB
chmod +x "$COUCHCOOP_COUCH_CLIENT_ROOT/scripts/build-hosted-web.sh"
check_host_sources

# Run the page steps against an unpacked client with Corepack alone on PATH.
sed -n '/^for node_root in /,/^done$/p; /^cargo fetch .*core\/wasm/p; /^# The hosted builder runs pnpm/,/^$/p' \
  "$repo_root/scripts/package-release.sh" > "$scratch/pages.sh"
(
  work_dir="$scratch/web-build"
  payload_dir="$work_dir/payload"
  mkdir -p "$source_parent/spirectl/presentation/web"
  printf '{"packageManager":"pnpm@10.26.0"}\n' > "$COUCHCOOP_COUCH_CLIENT_ROOT/web/package.json"
  printf '#!/usr/bin/env bash\necho "$PWD $*"\n' > "$scratch/bin/corepack"
  chmod +x "$scratch/bin/corepack"
  export PATH="$scratch/bin:$PATH"
  cargo() { printf '%s\n' "$*" > "$scratch/web-fetch"; }
  npm() {
    [[ "$COUCHCOOP_RELEASE_BUILD" == 1 && "$*" == "--prefix $repo_root/frontend run build" ]]
    mkdir -p "$COUCHCOOP_FRONTEND_OUT_DIR"
    printf 'legacy\n' > "$COUCHCOOP_FRONTEND_OUT_DIR/index.html"
  }
  source "$scratch/pages.sh" > "$scratch/installs"
  grep -Fxq "$COUCHCOOP_COUCH_CLIENT_ROOT/web pnpm install --frozen-lockfile" "$scratch/installs"
  grep -Fxq "fetch --locked --manifest-path $COUCHCOOP_COUCH_CLIENT_ROOT/core/wasm/Cargo.toml" "$scratch/web-fetch"
  grep -Fq 'pnpm@10.26.0 --dir web exec vite' "$payload_dir/frontend/index.html"
  grep -Fxq legacy "$payload_dir/frontend-legacy/index.html"
)

# The two libraries built in the release workspace, each into the directory the staging step reads.
awk '/^# The shared host library \(godot-couch-client, host\/\)/ { selected = 1 }
  selected { print }
  selected && /^done$/ { exit }
' "$repo_root/scripts/package-release.sh" > "$scratch/host-build.sh"
cat > "$scratch/couch/scripts/build-couch-host.sh" <<'SHHOST'
#!/usr/bin/env bash
set -euo pipefail
[[ "$1" == --target && "$3" == --out ]]
[[ "$2" != "${HOST_FAIL_TARGET:-}" ]] || { echo 'fixture host build failure' >&2; exit 1; }
python3 -I "$HOST_FIXTURE" "$2" "$4"
printf 'fixture licences of %s\n' "$2" > "$4/THIRD_PARTY_LICENSES.txt"
printf 'descriptor\n' > "$4/couch_host.gdextension"
SHHOST
chmod +x "$scratch/couch/scripts/build-couch-host.sh"
export HOST_FIXTURE="$repo_root/scripts/lib/couch-host-fixture.py"
build_host() {
  bash -euo pipefail -c 'repo_root="$1"; source "$2"' fixture "$scratch/couch" "$scratch/host-build.sh"
}
run_reject host-build-fails 'fixture host build failure' env HOST_FAIL_TARGET=windows \
  bash -euo pipefail -c "$(declare -f build_host); scratch='$scratch'; build_host"
build_host
# Staging: the libraries and their licences reach the payload, nothing else of the build does.
awk '/^# The host library, which the host.s process loads/ { selected = 1 }
  selected && /^$/ { exit }
  selected { print }
' "$repo_root/scripts/package-release.sh" > "$scratch/host-stage.sh"
mkdir -p "$scratch/couch/scripts/lib"
cp "$repo_root/scripts/lib/couch-host-library.py" "$repo_root/scripts/lib/render-capture-macos.py" "$scratch/couch/scripts/lib/"
mkdir -p "$COUCHCOOP_COUCH_CLIENT_ROOT/host/scripts"
cat > "$COUCHCOOP_COUCH_CLIENT_ROOT/host/scripts/build-ui.py" <<'PYUI'
import os
from pathlib import Path
import sys
assert len(sys.argv) == 3 and sys.argv[1] == "--out"
if os.environ.get("UI_FAIL") == "1":
    sys.exit("fixture dialog build failure")
out = Path(sys.argv[2])
out.parent.mkdir(parents=True, exist_ok=True)
out.write_text("GDPC fixture\n")
PYUI
stage_host() {
  rm -rf "$scratch/host-payload"
  bash -euo pipefail -c \
    'repo_root="$1"; payload_dir="$2"; macos_capture_dir="$3"; capture_targets=(linux windows macos); source "$4"' \
    fixture "$scratch/couch" "$scratch/host-payload" "$scratch/bundle" "$scratch/host-stage.sh"
}
stage_host
[[ "$(cd "$scratch/host-payload" && find . -type f | LC_ALL=C sort)" == "./couch-host/couch_host_ui.pck
./couch-host/linux/libcouch_host.so
./couch-host/macos/libcouch_host.dylib
./couch-host/windows/couch_host.dll
./licenses/couch-host/linux/THIRD_PARTY_LICENSES.txt
./licenses/couch-host/macos/THIRD_PARTY_LICENSES.txt
./licenses/couch-host/windows/THIRD_PARTY_LICENSES.txt" ]]
cmp "$scratch/bundle/libcouch_host.dylib" "$scratch/host-payload/couch-host/macos/libcouch_host.dylib"
for file in "$scratch/couch/.sts2/couch-host/linux/libcouch_host.so" \
  "$scratch/couch/.sts2/couch-host/windows/couch_host.dll" "$scratch/bundle/libcouch_host.dylib"; do
  target="${file%/*}"; target="${target##*/}"
  [[ "$target" != bundle ]] || target=macos
  cp "$file" "$scratch/kept-library"
  rm "$file"
  run_reject "host-$target-missing" "package-release: $target host library or its licences are missing" stage_host
  printf 'not a library\n' > "$file"
  run_reject "host-$target-wrong" "package-release: $target host library check failed" stage_host
  cp "$scratch/kept-library" "$file"
done
export -f stage_host
run_reject host-dialog-build-fails 'package-release: the host dialog pack was not built' env UI_FAIL=1 \
  scratch="$scratch" bash -euo pipefail -c stage_host
stage_host
# The included touch mod is built once and copied beside the Mod in every packaged lane. Run the packager's
# own blocks with a fixture build of the mod.
awk '/^# The touch mod is built once/ { selected = 1 }
  selected && /^$/ { exit }
  selected { print }
' "$repo_root/scripts/package-release.sh" > "$scratch/touch-lanes.sh"
awk '/^# The included copy of the touch mod/ { selected = 1 }
  selected && /^$/ { exit }
  selected { print }
' "$repo_root/scripts/package-release.sh" > "$scratch/touch-build.sh"
cat > "$scratch/touch-run.sh" <<'SHRUN'
set -euo pipefail
repo_root="$1" fixture="$2"
source "$repo_root/scripts/lib/release-lanes.sh"
read -ra lanes <<< "$3"
sdk_root_dir="$fixture/reference-sdk"
source_parent="$fixture/sources"
payload_dir="$fixture/payload"
build_reference_sdk() {
  printf '%s\n' "$1" >> "$fixture/built"
  mkdir -p "$sdk_root_dir/$1"
  : > "$sdk_root_dir/$1/sts2.dll"
}
mkdir -p "$source_parent/sts2-better-touch/scripts"
cat > "$source_parent/sts2-better-touch/scripts/build.sh" <<'SHTOUCH'
set -euo pipefail
[[ "$*" == --release && "$GameAssembliesV111" == /* && -f "$GameAssembliesV111/sts2.dll" ]]
[[ "${TOUCH_NO_ASSEMBLY:-0}" == 0 ]] || exit 0
out="$(dirname "$0")/../dist/included"
mkdir -p "$out"
printf 'touch mod\n' > "$out/CouchCoop.BetterTouch.dll"
SHTOUCH
# The lane loop leaves an SDK for each packaged lane.
for lane in "${lanes[@]}"; do
  build_reference_sdk "$lane"
  mkdir -p "$payload_dir/lanes/$(release_lane_dir_name "$lane")"
done
: > "$fixture/built"
source "$4/touch-lanes.sh"
printf '%s\n' "${audited_lanes[@]}" > "$fixture/audited"
source "$4/touch-build.sh"
SHRUN
run_touch() { bash "$scratch/touch-run.sh" "$repo_root" "$1" "$2" "$scratch"; }
run_touch "$scratch/touch-all" 'public-beta beta-v113'
[[ "$(find "$scratch/touch-all/payload/lanes" -name CouchCoop.BetterTouch.dll | wc -l)" -eq 2 ]]
for copy in "$scratch"/touch-all/payload/lanes/*/CouchCoop.BetterTouch.dll; do
  cmp "$copy" "$scratch/touch-all/sources/sts2-better-touch/dist/included/CouchCoop.BetterTouch.dll"
done
[[ ! -s "$scratch/touch-all/built" ]]
# Packaging only the other lane still audits and builds the oldest lane's SDK, for the mod alone.
run_touch "$scratch/touch-one" beta-v113
[[ "$(cat "$scratch/touch-one/audited")" == $'beta-v113\npublic-beta' ]]
[[ "$(cat "$scratch/touch-one/built")" == public-beta ]]
[[ "$(find "$scratch/touch-one/payload/lanes" -mindepth 1 -maxdepth 1 | wc -l)" -eq 1 ]]
[[ "$(find "$scratch/touch-one/payload/lanes" -name CouchCoop.BetterTouch.dll | wc -l)" -eq 1 ]]
run_reject touch-missing 'package-release: the touch mod build gave no CouchCoop.BetterTouch.dll' \
  env TOUCH_NO_ASSEMBLY=1 bash "$scratch/touch-run.sh" "$repo_root" "$scratch/touch-none" public-beta "$scratch"
# The mod ships, so its licence does too.
sed -n '/^cp "\$source_parent\/sts2-better-touch\/LICENSE"/p' "$repo_root/scripts/package-release.sh" \
  > "$scratch/touch-license.sh"
mkdir -p "$source_parent/sts2-better-touch"
printf 'sts2-better-touch licence\n' > "$source_parent/sts2-better-touch/LICENSE"
source "$scratch/touch-license.sh"
cmp "$source_parent/sts2-better-touch/LICENSE" "$license_dir/sts2-better-touch-LICENSE"
# A release stages and records the pinned commit, not the repository's HEAD.
pin_repo="$scratch/pin/sts2-better-touch"
git init -q --object-format=sha256 "$pin_repo"
for revision in pinned later; do
  printf '%s\n' "$revision" > "$pin_repo/revision"
  git -C "$pin_repo" add revision
  git -C "$pin_repo" -c user.name=fixture -c user.email=fixture@example.invalid commit -qm "$revision"
done
pinned_commit="$(git -C "$pin_repo" rev-parse 'HEAD~1')"
jq -n --arg repository "file://$pin_repo" --arg commit "$pinned_commit" \
  '{dependencies: {"sts2-better-touch": {repository: $repository, commit: $commit}}}' > "$scratch/pin/deps.json"
sed -n '/^  better_touch_commit="\$(jq/p' "$repo_root/scripts/package-release.sh" > "$scratch/touch-record.sh"
(
  snapshot=0
  deps="$scratch/pin/deps.json"
  source_parent="$scratch/pin/staged"
  mkdir -p "$source_parent"
  staged_sibling_repos=(sts2-better-touch)
  source "$scratch/snapshot-siblings.sh"
  [[ "$(cat "$source_parent/sts2-better-touch/revision")" == pinned ]]
  [[ "$sibling_commit_sts2_better_touch" == "$pinned_commit" ]]
  source "$scratch/touch-record.sh"
  [[ "$better_touch_commit" == "$pinned_commit" ]]
)
# A linked worktree has no checkout beside it and takes the one beside the main checkout.
git init -q "$scratch/linked/couch"
git -C "$scratch/linked/couch" -c user.name=fixture -c user.email=fixture@example.invalid \
  commit -qm main --allow-empty
git -C "$scratch/linked/couch" worktree add -qb round "$scratch/linked/couch/.worktrees/round"
mkdir -p "$scratch/linked/sts2-better-touch"
(
  source "$repo_root/scripts/lib/renderer-source-roots.sh"
  unset CouchCoopBetterTouchRoot
  [[ "$(couchcoop_better_touch_root "$scratch/linked/couch/.worktrees/round")" -ef "$scratch/linked/sts2-better-touch" ]]
  [[ "$(CouchCoopBetterTouchRoot="$scratch/chosen" couchcoop_better_touch_root "$scratch/linked/couch")" == "$scratch/chosen" ]]
)
echo 'test-package-release-macos: 42 cases plus client source and browser build checks passed'
