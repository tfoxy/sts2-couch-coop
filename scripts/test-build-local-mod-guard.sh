#!/usr/bin/env bash
# Hermetic build/deploy guard checks: copied scripts, fake installs and stubbed build tools only.
set -uo pipefail
export RIG_EXEC_HELD=fixture
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
command -v jq >/dev/null 2>&1 || { echo "test-build-local-mod-guard: jq is required" >&2; exit 1; }

pass=0; fail=0
eq() {
  if [[ "$2" == "$3" ]]; then pass=$((pass+1))
  else fail=$((fail+1)); printf 'FAIL  %s\n        want: %s\n        got:  %s\n' "$1" "$2" "$3" >&2; fi
}
ok() {
  local desc="$1"; shift
  if "$@" >/dev/null 2>&1; then pass=$((pass+1))
  else fail=$((fail+1)); printf 'FAIL  %s\n' "$desc" >&2; fi
}

tmp="$(mktemp -d)" || exit 1
trap 'rm -rf "$tmp"' EXIT
fixture="$tmp/repo with spaces"
stubbin="$tmp/bin"
log="$tmp/log"
stable="$tmp/game stable"
beta="$tmp/game beta"
mkdir -p "$fixture/scripts/lib" "$stubbin" "$log" \
  "$stable/assemblies" "$stable/mods" "$beta/assemblies" "$beta/mods"
cp "$repo_root/scripts/build-local-mod.sh" "$repo_root/scripts/stamp-local-mod.sh" \
  "$repo_root/scripts/build-couch-host.sh" "$fixture/scripts/"
cp "$repo_root/scripts/lib/renderer-source-roots.sh" "$repo_root/scripts/lib/client-pack.sh" \
  "$repo_root/scripts/lib/client-pack-godot.sh" "$fixture/scripts/lib/"
for helper in build-msdf-generator build-render-stream; do
  printf '#!/usr/bin/env bash\nexit 0\n' > "$fixture/scripts/$helper.sh"
  chmod +x "$fixture/scripts/$helper.sh"
done
printf '{"version":"v0.107.1"}\n' > "$stable/release_info.json"
printf '{"version":"v0.113.0"}\n' > "$beta/release_info.json"
printf 'game:\n  path: "%s"\n  assembliesDir: "%s/assemblies"\n' "$stable" "$stable" > "$fixture/sts2.local.yaml"

cat > "$stubbin/sts2" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$BUILD_GUARD_LOG/resolve"
cat "$BUILD_GUARD_RESOLVE"
STUB
cat > "$stubbin/dotnet" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$@" >> "$BUILD_GUARD_LOG/$1"
if [[ "$1" == publish ]]; then
  if [[ ${CLANG:-} == /missing/clang && ${CouchClientPredictor:-true} != false ]]; then exit 1; fi
  while [[ $# -gt 0 ]]; do
    if [[ "$1" == -o ]]; then
      printf '{"version":"0.0.0"}\n' > "$2/couchcoop.json"
      break
    fi
    shift
  done
elif [[ "$1" == build && ${FAIL_HOT_RELOAD:-} == 1 ]]; then
  exit 1
elif [[ "$1" == msbuild ]]; then
  printf '%s\n' "${STS2_ASSEMBLIES_DIR:-}" "${CouchCoopLocalConfigPath:-}" > "$BUILD_GUARD_LOG/probe-env"
fi
STUB
mkdir -p "$tmp/godot-couch-client/scripts"
cat > "$tmp/godot-couch-client/scripts/build-hosted-web.sh" <<'STUB'
#!/usr/bin/env bash
set -eu
[[ ! -e "$1" ]]
printf '%s\n' "$COUCHCLIENT_SCENEWIRE_ROOT" > "$BUILD_GUARD_LOG/web-source"
mkdir -p "$1"
printf 'hosted\n' > "$1/index.html"
[[ ${FAIL_PAGE:-} != hosted ]]
STUB
chmod +x "$tmp/godot-couch-client/scripts/build-hosted-web.sh"
cat > "$stubbin/npm" <<'STUB'
#!/usr/bin/env bash
set -eu
[[ "$3 $4" == "run build" ]]
mkdir -p "$COUCHCOOP_FRONTEND_OUT_DIR"
printf 'legacy\n' > "$COUCHCOOP_FRONTEND_OUT_DIR/index.html"
printf 'entry\n' > "$COUCHCOOP_FRONTEND_OUT_DIR/app-boot"
[[ ${FAIL_PAGE:-} != legacy ]]
STUB
chmod +x "$stubbin/sts2" "$stubbin/dotnet" "$stubbin/npm"

resolve_config() { # assemblies, config dir, game path
  jq -n --arg assemblies "$1" --arg config "$2" --arg game "$3" \
    '{assembliesDir:$assemblies, configDir:$config, gamePath:$game, modsDir:($game + "/mods")}' > "$tmp/resolve.json"
  rm -f "$log/"*
}
run() {
  env -u STS2_ASSEMBLIES_DIR -u CouchCoopLocalConfigPath -u SPIRECTL_CONFIG_DIR \
    -u SPIRECTL_DEPLOY_OUTPUT_DIR -u COUCHCOOP_LOCAL_MOD_DIR \
    -u COUCHCOOP_COUCH_CLIENT_ROOT -u COUCHCOOP_REQUIRE_CLIENT_PACK -u COUCH_PACK_GODOT \
    -u COUCH_PACK_SIGNING_KEY -u COUCH_PACK_DEV_PUBLISHER -u COUCH_PACK_VERSION \
    PATH="$stubbin:$PATH" BUILD_GUARD_LOG="$log" BUILD_GUARD_RESOLVE="$tmp/resolve.json" \
    "$@" > "$tmp/stdout" 2> "$tmp/stderr"
}
build() { run bash "$fixture/scripts/build-local-mod.sh" "$@"; }
both_builds_use() {
  ok "publish receives $1" grep -qxF -- "$1" "$log/publish"
  ok "hot-reload receives $1" grep -qxF -- "$1" "$log/build"
}

echo '== mismatch refuses before publishing or cleaning the existing deploy =='
resolve_config "$stable/assemblies" "$fixture" "$beta"
output="$beta/mods/couchcoop"
mkdir -p "$output/lanes/old"
touch "$output/keep.dll" "$output/lanes/old/keep.dll"
build --output "$output"
eq 'mismatch exits 3' 3 "$?"
ok 'no publish was invoked' test ! -e "$log/publish"
ok 'no hot-reload build was invoked' test ! -e "$log/build"
ok 'top-level deploy files survive' test -f "$output/keep.dll"
ok 'release lanes survive' test -f "$output/lanes/old/keep.dll"
ok 'diagnostic names compiled version' grep -qF 'v0.107.1' "$tmp/stderr"
ok 'diagnostic names target version' grep -qF 'v0.113.0' "$tmp/stderr"
ok 'diagnostic names assemblies path' grep -qF "$stable/assemblies" "$tmp/stderr"
ok 'diagnostic names target path' grep -qF "$beta" "$tmp/stderr"
ok 'diagnostic suggests the wrapper' grep -qF 'scripts/with-game-branch.sh <branch> -- scripts/build-local-mod.sh' "$tmp/stderr"
ok 'diagnostic suggests listing branches' grep -qF 'scripts/with-game-branch.sh list' "$tmp/stderr"

echo '== missing jq refuses before publishing or cleaning the existing deploy =='
no_jq_bin="$tmp/no-jq-bin"
mkdir -p "$no_jq_bin"
for tool in bash dirname sed head cp mktemp find rm mkdir mv date cat; do
  ln -s "$(command -v "$tool")" "$no_jq_bin/$tool"
done
for tool in sts2 dotnet npm; do
  ln -s "$stubbin/$tool" "$no_jq_bin/$tool"
done
resolve_config "$stable/assemblies" "$fixture" "$beta"
run PATH="$no_jq_bin" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'missing jq fails early' 1 "$?"
ok 'missing jq has a clear diagnostic' grep -qF 'jq is required' "$tmp/stderr"
ok 'missing jq never publishes' test ! -e "$log/publish"
ok 'missing jq never builds hot-reload' test ! -e "$log/build"
ok 'missing jq preserves top-level deploy files' test -f "$output/keep.dll"
ok 'missing jq preserves release lanes' test -f "$output/lanes/old/keep.dll"

echo '== predictor compiler failure leaves the previous install intact =='
resolve_config "$beta/assemblies" "$fixture" "$beta"
echo previous > "$output/couchcoop.json"
run CLANG=/missing/clang CouchClientPredictor=true bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'missing compiler fails publish' 1 "$?"
ok 'compiler failure preserves assembly' test -f "$output/keep.dll"
ok 'compiler failure preserves lanes' test -f "$output/lanes/old/keep.dll"
eq 'compiler failure preserves manifest' previous "$(cat "$output/couchcoop.json")"
echo stamp > "$output/build-info.txt"
mkdir -p "$output/hot-reload"
echo previous > "$output/hot-reload/previous.dll"
run FAIL_HOT_RELOAD=1 bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'second compilation failure stops deployment' 1 "$?"
ok 'hot-reload failure preserves assembly' test -f "$output/keep.dll"
ok 'hot-reload failure preserves lanes' test -f "$output/lanes/old/keep.dll"
eq 'hot-reload failure preserves manifest' previous "$(cat "$output/couchcoop.json")"
eq 'hot-reload failure preserves stamp' stamp "$(cat "$output/build-info.txt")"
eq "hot-reload failure preserves previous hot-reload assembly" previous "$(cat "$output/hot-reload/previous.dll")"
run CLANG=/missing/clang CouchClientPredictor=false bash "$fixture/scripts/build-local-mod.sh" --output "$tmp/disabled"
eq 'predictor opt-out needs no compiler' 0 "$?"

echo '== matching resolved paths feed both builds, with exactly one resolve =='
resolve_config "$beta/assemblies" "$fixture" "$beta"
build --output "$output"
eq 'match succeeds' 0 "$?"
both_builds_use "-p:Sts2AssembliesDir=$beta/assemblies"
eq 'one resolve includes assembliesDir' '--json config resolve modsDir gamePath assembliesDir' "$(cat "$log/resolve")"
ok 'stale top-level assembly was removed' test ! -e "$output/keep.dll"
ok 'stale release lanes were removed' test ! -e "$output/lanes"
eq 'stamp probes the selected assemblies' "$beta/assemblies" "$(head -n 1 "$log/probe-env")"

echo '== default output uses the same cached resolve =='
resolve_config "$beta/assemblies" "$fixture" "$beta"
build
eq 'default output succeeds' 0 "$?"
eq 'default output resolves once' '--json config resolve modsDir gamePath assembliesDir' "$(cat "$log/resolve")"
eq 'default output follows CLI modsDir' "$output" "$(tail -n 1 "$tmp/stdout" | jq -r .outputDir)"

echo '== a different config directory follows the CLI into MSBuild =='
config_dir="$tmp/branch config"
mkdir -p "$config_dir"
cp "$fixture/sts2.local.yaml" "$config_dir/sts2.local.yaml"
resolve_config "$beta/assemblies" "$config_dir" "$beta"
run SPIRECTL_CONFIG_DIR="$config_dir" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'external config succeeds' 0 "$?"
both_builds_use "-p:CouchCoopLocalConfigPath=$config_dir/sts2.local.yaml"
eq 'stamp probes the selected config' "$config_dir/sts2.local.yaml" "$(tail -n 1 "$log/probe-env")"
mv "$fixture/sts2.local.yaml" "$tmp/repo-config.yaml"
build --output "$output"
eq 'external config works without a repo-root local config' 0 "$?"
mv "$tmp/repo-config.yaml" "$fixture/sts2.local.yaml"

echo '== the wrapper assemblies environment override wins =='
resolve_config "$stable/assemblies" "$fixture" "$beta"
run STS2_ASSEMBLIES_DIR="$beta/assemblies" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'matching env override succeeds' 0 "$?"
both_builds_use "-p:Sts2AssembliesDir=$beta/assemblies"
resolve_config "$beta/assemblies" "$fixture" "$beta"
run STS2_ASSEMBLIES_DIR="$stable/assemblies" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'mismatching env override is checked' 3 "$?"
ok 'override mismatch never publishes' test ! -e "$log/publish"

echo '== explicit output and deploy environment identify their actual target =='
for output_env in SPIRECTL_DEPLOY_OUTPUT_DIR COUCHCOOP_LOCAL_MOD_DIR; do
  resolve_config "$stable/assemblies" "$fixture" "$stable"
  run "$output_env=$output" bash "$fixture/scripts/build-local-mod.sh"
  eq "$output_env target mismatch refuses" 3 "$?"
  ok "$output_env mismatch never publishes" test ! -e "$log/publish"
done
resolve_config "$stable/assemblies" "$fixture" "$stable"
build --output "$output"
eq '--output overrides the resolved game for the guard' 3 "$?"
ok 'explicit mismatch never publishes' test ! -e "$log/publish"

echo '== unknown versions continue with a skip reason =='
sdk="$tmp/reference-sdk"
mkdir -p "$sdk"
resolve_config "$sdk" "$fixture" "$beta"
build --output "$output"
eq 'reference SDK with no release info succeeds' 0 "$?"
ok 'unknown compiled version reports guard skipped' grep -qi 'guard skipped.*compiled.*release_info.json' "$tmp/stderr"
both_builds_use "-p:Sts2AssembliesDir=$sdk"
scratch="$tmp/scratch/mods/couchcoop"
resolve_config "$stable/assemblies" "$fixture" "$tmp/scratch"
build --output "$scratch"
eq 'unknown target version succeeds' 0 "$?"
ok 'unknown target reports guard skipped' grep -qi 'guard skipped.*target.*release_info.json' "$tmp/stderr"
printf '{broken json\n' > "$tmp/scratch/release_info.json"
build --output "$scratch"
eq 'malformed release info is unknown' 0 "$?"
ok 'malformed release info reports guard skipped' grep -qi 'guard skipped.*target' "$tmp/stderr"

echo '== no CLI: the local YAML still supplies assemblies =='
barebin="$tmp/no-cli-bin"
mkdir -p "$barebin"
for tool in bash dirname sed head cp mktemp find rm mkdir jq mv date cat; do
  ln -s "$(command -v "$tool")" "$barebin/$tool"
done
ln -s "$stubbin/dotnet" "$barebin/dotnet"
ln -s "$stubbin/npm" "$barebin/npm"
resolve_config "$beta/assemblies" "$fixture" "$beta"
run PATH="$barebin" bash "$fixture/scripts/build-local-mod.sh" --output "$stable/mods/couchcoop"
eq 'sed fallback succeeds without sts2' 0 "$?"
both_builds_use "-p:Sts2AssembliesDir=$stable/assemblies"
ok 'no CLI resolver ran' test ! -e "$log/resolve"
printf 'game:\n  path: "%s"\n' "$stable" > "$fixture/sts2.local.yaml"
resolve_config '' "$fixture" "$stable"
build --output "$stable/mods/couchcoop"
eq 'missing assembliesDir fails before compiling' 1 "$?"
ok 'missing assembliesDir has a setup error' grep -qF 'game.assembliesDir' "$tmp/stderr"
ok 'missing assembliesDir never publishes' test ! -e "$log/publish"

printf 'game:\n  path: "%s"\n  assembliesDir: "%s/assemblies"\n' "$stable" "$stable" > "$fixture/sts2.local.yaml"

echo '== the hosted and legacy pages replace separate trees together =='
resolve_config "$beta/assemblies" "$fixture" "$beta"
run COUCHCOOP_COUCH_CLIENT_ROOT="$tmp/missing" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'missing checkout fails' 1 "$?"
ok 'missing checkout names the override' grep -Fq COUCHCOOP_COUCH_CLIENT_ROOT "$tmp/stderr"
ok 'missing checkout fails before publish' test ! -e "$log/publish"
mkdir -p "$output/frontend" "$output/frontend-legacy"
printf 'old\n' > "$output/frontend/app-boot"
printf 'stale\n' > "$output/frontend-legacy/sw.js"
for page in hosted legacy; do
  run FAIL_PAGE="$page" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
  eq "failed $page build stops the deploy" 1 "$?"
  ok "$page failure leaves the earlier root in place" grep -qx old "$output/frontend/app-boot"
  ok "$page failure leaves the earlier legacy tree in place" grep -qx stale "$output/frontend-legacy/sw.js"
done
run COUCHCOOP_SCENEWIRE_ROOT="$tmp/selected wire" COUCHCLIENT_SCENEWIRE_ROOT="$tmp/wrong" \
  bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'both pages build' 0 "$?"
ok 'hosted builder uses the selected Scenewire' grep -Fxq "$tmp/selected wire" "$log/web-source"
ok 'root is the hosted page' grep -qx hosted "$output/frontend/index.html"
ok 'legacy has its own index' grep -qx legacy "$output/frontend-legacy/index.html"
ok 'boot manifest follows the legacy page' test -s "$output/frontend-legacy/app-boot"
ok 'no legacy file remains under root' test ! -e "$output/frontend/app-boot"
ok 'no stale worker remains under legacy' test ! -e "$output/frontend-legacy/sw.js"

echo '== the client pack is skipped with a note when its tools are absent =='
resolve_config "$beta/assemblies" "$fixture" "$beta"
mkdir -p "$output/client-pack"
touch "$output/client-pack/stale.pck"
run COUCH_PACK_GODOT="$tmp/absent-godot" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'build without the pack signing tool succeeds' 0 "$?"
ok 'missing tool is reported' grep -qF 'skipping the client pack: no pack signing tool' "$tmp/stderr"
ok 'a stale pack is not left behind' test ! -e "$output/client-pack"
resolve_config "$beta/assemblies" "$fixture" "$beta"
run COUCH_PACK_GODOT="$tmp/absent-godot" COUCHCOOP_REQUIRE_CLIENT_PACK=1 \
  bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'a required pack without its tools fails' 1 "$?"
ok 'required pack names the reason' grep -qF 'COUCHCOOP_REQUIRE_CLIENT_PACK=1 but the client pack cannot be built' "$tmp/stderr"
ok 'a required pack fails before publishing' test ! -e "$log/publish"
client="$tmp/couch client"
mkdir -p "$client/tools"
cp -R "$tmp/godot-couch-client/scripts" "$client/"
touch "$client/tools/sign-pack.py"
run COUCHCOOP_COUCH_CLIENT_ROOT="$client" COUCH_PACK_GODOT="$tmp/absent-godot" COUCHCOOP_REQUIRE_CLIENT_PACK=1 \
  bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'a required pack without Godot fails' 1 "$?"
ok 'missing Godot is reported' grep -qF 'no Godot 4.8 editor' "$tmp/stderr"

printf '#!/usr/bin/env bash\necho 4.8.stable.official.fixture\n' > "$tmp/godot"
printf '#!/usr/bin/env bash\necho 4.5.1.stable.official.fixture\n' > "$tmp/godot-4.5.1"
printf '#!/usr/bin/env bash\necho 4.8.stable.mono.official.fixture\n' > "$tmp/godot-mono"
chmod +x "$tmp/godot" "$tmp/godot-4.5.1" "$tmp/godot-mono"
mkdir -p "$fixture/client-pack"
cat > "$fixture/client-pack/build.sh" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$COUCHCOOP_COUCH_CLIENT_ROOT" "$COUCH_PACK_GODOT" > "$BUILD_GUARD_LOG/pack-env"
printf 'key=%s\ndev=%s\nversion=%s\n' "${COUCH_PACK_SIGNING_KEY-<unset>}" "${COUCH_PACK_DEV_PUBLISHER-<unset>}" \
  "${COUCH_PACK_VERSION-<unset>}" > "$BUILD_GUARD_LOG/pack-signing"
out="$(dirname "$0")/build/client-pack"
mkdir -p "$out"
printf 'pack bytes\n' > "$out/pack.tmp"
sha="$(sha256sum "$out/pack.tmp" | cut -d' ' -f1)"
mv "$out/pack.tmp" "$out/$sha.pck"
printf 'stale\n' > "$out/$(printf '0%.0s' {1..64}).pck"
inner="$(printf '{"format":2,"sha256":"%s"}' "$sha" | base64 -w0)"
printf '{"format":2,"manifest":"%s","signature":"","publicKeyPem":""}\n' "$inner" > "$out/manifest.json"
echo 'publisher fingerprint: fixture'
STUB
chmod +x "$fixture/client-pack/build.sh"
printf 'release key fixture\n' > "$tmp/release.pem"

echo '== a local pack needs official non-mono Godot 4.8, decided before anything is written =='
mkdir -p "$fixture/private"
for editor in godot-4.5.1 godot-mono; do
  resolve_config "$beta/assemblies" "$fixture" "$beta"
  run COUCHCOOP_COUCH_CLIENT_ROOT="$client" COUCH_PACK_GODOT="$tmp/$editor" \
    bash "$fixture/scripts/build-local-mod.sh" --output "$output"
  eq "$editor: optional pack skips and the deploy succeeds" 0 "$?"
  ok "$editor: skip names the editor" grep -qF 'skipping the client pack: no Godot 4.8 editor' "$tmp/stderr"
  ok "$editor: pack build never ran" test ! -e "$log/pack-signing"
  ok "$editor: no pack is deployed" test ! -e "$output/client-pack"
  eq "$editor: stdout still ends with the deploy JSON" "$output" "$(tail -n 1 "$tmp/stdout" | jq -r .outputDir)"
  resolve_config "$beta/assemblies" "$fixture" "$beta"
  run COUCHCOOP_COUCH_CLIENT_ROOT="$client" COUCH_PACK_GODOT="$tmp/$editor" COUCHCOOP_REQUIRE_CLIENT_PACK=1 \
    bash "$fixture/scripts/build-local-mod.sh" --output "$output"
  eq "$editor: a required pack fails" 1 "$?"
  ok "$editor: a required pack fails before publishing" test ! -e "$log/publish"
done

echo '== a local deploy signs as the development publisher, never with the release key =='
resolve_config "$beta/assemblies" "$fixture" "$beta"
run COUCHCOOP_COUCH_CLIENT_ROOT="$client" COUCH_PACK_GODOT="$tmp/godot" \
  COUCH_PACK_SIGNING_KEY="$tmp/release.pem" COUCH_PACK_VERSION=9.9.9 \
  bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'build with an exported release key succeeds' 0 "$?"
eq 'pack build never sees the release key, a version override, or a missing dev publisher' \
  "$(printf 'key=<unset>\ndev=1\nversion=<unset>')" "$(cat "$log/pack-signing")"

echo '== without the private companion the local pack has no development key, so it is skipped =='
mv "$fixture/private" "$tmp/private-kept"
for key_env in COUCH_PACK_SIGNING_KEY= "COUCH_PACK_SIGNING_KEY=$tmp/release.pem"; do
  resolve_config "$beta/assemblies" "$fixture" "$beta"
  run COUCHCOOP_COUCH_CLIENT_ROOT="$client" COUCH_PACK_GODOT="$tmp/godot" "$key_env" \
    bash "$fixture/scripts/build-local-mod.sh" --output "$output"
  eq "no companion ($key_env): optional pack skips" 0 "$?"
  ok "no companion ($key_env): skip is reported" grep -qF 'skipping the client pack: no development key' "$tmp/stderr"
  ok "no companion ($key_env): pack build never ran" test ! -e "$log/pack-signing"
  resolve_config "$beta/assemblies" "$fixture" "$beta"
  run COUCHCOOP_COUCH_CLIENT_ROOT="$client" COUCH_PACK_GODOT="$tmp/godot" "$key_env" COUCHCOOP_REQUIRE_CLIENT_PACK=1 \
    bash "$fixture/scripts/build-local-mod.sh" --output "$output"
  eq "no companion ($key_env): a required pack fails" 1 "$?"
  ok "no companion ($key_env): a required pack fails before publishing" test ! -e "$log/publish"
done
mv "$tmp/private-kept" "$fixture/private"

echo '== the client pack is staged beside frontend/ as a release stages it =='
resolve_config "$beta/assemblies" "$fixture" "$beta"
run COUCHCOOP_COUCH_CLIENT_ROOT="$client" COUCH_PACK_GODOT="$tmp/godot" \
  bash "$fixture/scripts/build-local-mod.sh" --output "$output"
eq 'build with the pack tools succeeds' 0 "$?"
pack_sha="$(printf 'pack bytes\n' | sha256sum | cut -d' ' -f1)"
eq 'client-pack holds the manifest and its PCK only' "$(printf '%s\n' manifest "$pack_sha.pck" | LC_ALL=C sort)" \
  "$(cd "$output/client-pack" && find . -type f | sed 's#^\./##' | LC_ALL=C sort)"
ok 'manifest is installed without an extension' cmp "$fixture/client-pack/build/client-pack/manifest.json" "$output/client-pack/manifest"
eq 'pack build receives the Couch Client checkout' "$client" "$(head -n 1 "$log/pack-env")"
eq 'pack build receives the Godot editor' "$tmp/godot" "$(tail -n 1 "$log/pack-env")"
ok 'pack build output stays off stdout' bash -c '! grep -qF "publisher fingerprint" "$1"' _ "$tmp/stdout"
eq 'stdout still ends with the deploy JSON' "$output" "$(tail -n 1 "$tmp/stdout" | jq -r .outputDir)"

echo '== the host library is built when its sources change, kept when they do not =='
mkdir -p "$client/host/scripts" "$client/host/core"
echo one > "$client/host/core/lib.rs"
cat > "$client/host/scripts/build.sh" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
# usage as the library's: --target T --out DIR
printf '%s\n' "$2" >> "$BUILD_GUARD_LOG/host-build"
[[ -z ${FAIL_HOST_BUILD:-} ]] || exit 1
mkdir -p "$4"
cp "$(dirname "$0")/../core/lib.rs" "$4/libcouch_host.so"
cp "$4/libcouch_host.so" "$4/libcouch_host.dylib"
echo licences > "$4/THIRD_PARTY_LICENSES.txt"
echo extension > "$4/couch_host.gdextension"
STUB
# The host dialog's pack builder. Its source here is one file, so the deployed pack says which one it packed.
mkdir -p "$client/host/ui"
echo dialog-one > "$client/host/ui/dialog.gd"
cat > "$client/host/scripts/build-ui.py" <<'STUB'
import os
import sys
from pathlib import Path

assert len(sys.argv) == 3 and sys.argv[1] == "--out"
if os.environ.get("FAIL_DIALOG_BUILD"):
    sys.exit("fixture dialog build failure")
out = Path(sys.argv[2])
out.parent.mkdir(parents=True, exist_ok=True)
out.write_bytes((Path(__file__).parents[1] / "ui" / "dialog.gd").read_bytes())
print(f"{out}: wrote")
STUB
host_target=linux
[[ "$(uname -s)" != Darwin ]] || host_target=macos
host_library=libcouch_host.so
[[ "$host_target" == linux ]] || host_library=libcouch_host.dylib
host_deployed="$output/couch-host/$host_target"
host_build() {
  resolve_config "$beta/assemblies" "$fixture" "$beta"
  run COUCHCOOP_COUCH_CLIENT_ROOT="$client" "$@" bash "$fixture/scripts/build-local-mod.sh" --output "$output"
}
host_build
eq 'build with host sources succeeds' 0 "$?"
eq 'first deploy builds the library' "$host_target" "$(cat "$log/host-build")"
eq 'the library is deployed' one "$(cat "$host_deployed/$host_library")"
ok 'its licences go with it' test -f "$host_deployed/THIRD_PARTY_LICENSES.txt"
ok 'nothing else is deployed' test ! -e "$host_deployed/couch_host.gdextension"
eq 'the dialog pack is deployed beside the system folder' dialog-one "$(cat "$output/couch-host/couch_host_ui.pck")"
eq 'stdout still ends with the deploy JSON' "$output" "$(tail -n 1 "$tmp/stdout" | jq -r .outputDir)"
host_build
eq 'a second build succeeds' 0 "$?"
ok 'unchanged sources are not rebuilt' test ! -e "$log/host-build"
eq 'the kept library is deployed again' one "$(cat "$host_deployed/$host_library")"
echo two > "$client/host/core/lib.rs"
host_build
eq 'changed sources are rebuilt' "$host_target" "$(cat "$log/host-build")"
eq 'the new library is deployed' two "$(cat "$host_deployed/$host_library")"
echo three > "$client/host/core/lib.rs"
echo keep > "$output/keep.dll"
host_build FAIL_HOST_BUILD=1
eq 'a failed library build fails the deploy' 1 "$?"
ok 'a failed library build never publishes' test ! -e "$log/publish"
ok 'the install is left as it was' test -f "$output/keep.dll"
eq 'the deployed library is left as it was' two "$(cat "$host_deployed/$host_library")"
host_build
eq 'a failed build is tried again' "$host_target" "$(cat "$log/host-build")"
echo dialog-two > "$client/host/ui/dialog.gd"
host_build
eq 'a changed dialog is packed again' dialog-two "$(cat "$output/couch-host/couch_host_ui.pck")"
echo dialog-three > "$client/host/ui/dialog.gd"
echo keep > "$output/keep.dll"
host_build FAIL_DIALOG_BUILD=1
eq 'a failed dialog build fails the deploy' 1 "$?"
ok 'a failed dialog build never publishes' test ! -e "$log/publish"
ok 'the install is left as it was' test -f "$output/keep.dll"
eq 'the deployed pack is left as it was' dialog-two "$(cat "$output/couch-host/couch_host_ui.pck")"
mv "$client/host/scripts/build-ui.py" "$tmp/build-ui-kept"
host_build
eq 'a checkout without the dialog builder still deploys' 0 "$?"
ok 'the missing pack is reported' grep -qF 'skipping the host dialog pack' "$tmp/stderr"
ok 'no stale pack is left' test ! -e "$output/couch-host/couch_host_ui.pck"
ok 'the library still ships' test -f "$host_deployed/$host_library"
mv "$tmp/build-ui-kept" "$client/host/scripts/build-ui.py"
mv "$client/host" "$tmp/host-kept"
host_build
eq 'a checkout without host/ still deploys' 0 "$?"
ok 'the skip is reported' grep -qF 'skipping the host library' "$tmp/stderr"
ok 'no stale library is left' test ! -e "$output/couch-host"

printf '\nbuild-local-mod-guard: %d passed, %d failed\n' "$pass" "$fail"
[[ "$fail" -eq 0 ]]
