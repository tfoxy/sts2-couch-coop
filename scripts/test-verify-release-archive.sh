#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
verifier="$repo_root/scripts/verify-release-archive.sh"
# shellcheck source=lib/release-lanes.sh
source "$repo_root/scripts/lib/release-lanes.sh"
fixture_root="$(mktemp -d "${TMPDIR:-/tmp}/couchcoop-release-verifier-tests.XXXXXX")"
trap 'rm -rf "$fixture_root"' EXIT

fail() {
  echo "test-verify-release-archive: $*" >&2
  exit 1
}

loader_project="$repo_root/src/CouchCoop.Mod.Loader/CouchCoop.Mod.Loader.csproj"
grep -Fq 'Include="System.Diagnostics.DiagnosticSource"' "$loader_project" \
  || fail "loader does not pin the bundled DiagnosticSource package"
grep -Fq 'Version="[10.0.10]"' "$loader_project" \
  || fail "loader does not pin DiagnosticSource 10.0.10 exactly"
grep -Fq 'CopyToPublishDirectory="PreserveNewest"' "$loader_project" \
  || fail "loader does not copy DiagnosticSource into release publish output"

lane_assemblies=()
while IFS= read -r assembly; do lane_assemblies+=("$assembly"); done < <(release_lane_assembly_names)
known_lanes=()
while IFS= read -r lane; do known_lanes+=("$lane"); done < <(release_lane_known_names)
[[ "${known_lanes[*]}" == "public-beta beta-v113" ]] || fail "release must carry only the current lanes"
[[ "$RELEASE_LANE_DEFAULT" == public-beta ]] || fail "public-beta must serve the normal game"
[[ "$(release_lane_steam_branch public-beta)" == public ]] || fail "public-beta must cover Steam stable"
[[ "$(release_payload_min_game_version "${known_lanes[@]}")" == v0.111.0 ]] \
  || fail "release must require game v0.111.0 or newer"
[[ "$(release_lane_game_api beta-v113)" == v113 ]] || fail "beta-v113 must compile the v113 API"
[[ "$(release_lane_game_build beta-v113)" == v0.113.0 ]] || fail "beta-v113 must target game v0.113.0"
[[ "$(release_lane_game_floor beta-v113)" == v0.113.0 ]] || fail "beta-v113 must start at v0.113.0"
[[ "$(release_lane_steam_branch beta-v113)" == public-beta ]] || fail "beta-v113 must cover the beta branch"

# ------------------------------------------------------------------------------------------------
# The lane table itself. A lane that exists on disk but is unreviewed here (or the reverse) would
# leave a payload that passes the gate and still strands a branch, so the two lists must agree.
# ------------------------------------------------------------------------------------------------
diff \
  <(printf '%s\n' "${known_lanes[@]}" | LC_ALL=C sort) \
  <(release_lane_discover "$repo_root/eng/Sts2.ReferenceSdk" | LC_ALL=C sort) \
  || fail "release_lane_known_names does not match the lanes in eng/Sts2.ReferenceSdk"
# A retired lane leaves only its ignored obj/ behind in a checkout that once built it. That is not a
# lane, and it must not stop a release; a directory with anything else in it still fails loudly.
discover_root="$fixture_root/discover-sdk"
for lane in "${known_lanes[@]}"; do
  mkdir -p "$discover_root/$lane"
  : > "$discover_root/$lane/Sts2.ReferenceSdk.$lane.csproj"
done
mkdir -p "$discover_root/stable/obj" "$discover_root/obj"
diff \
  <(printf '%s\n' "${known_lanes[@]}" | LC_ALL=C sort) \
  <(release_lane_discover "$discover_root" | LC_ALL=C sort) \
  || fail "a retired lane's leftover obj/ was read as a lane"
: > "$discover_root/stable/README.md"
if release_lane_discover "$discover_root" >/dev/null 2>"$fixture_root/discover.err"; then
  fail "a lane directory with content but no project was silently skipped"
fi
grep -qF 'holds no Sts2.ReferenceSdk.stable.csproj' "$fixture_root/discover.err" \
  || fail "unexpected discovery error: $(cat "$fixture_root/discover.err")"
for lane in "${known_lanes[@]}"; do
  [[ "$(release_lane_game_floor "$lane")" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] \
    || fail "lane $lane has no vMAJOR.MINOR.PATCH floor"
  [[ "$(release_lane_dir_name "$lane")" == "$(release_lane_game_floor "$lane" | tr -d v)" ]] \
    || fail "lane $lane directory name is not its bare floor"
  [[ "$(release_lane_from_dir_name "$(release_lane_dir_name "$lane")")" == "$lane" ]] \
    || fail "lane $lane does not round-trip through its directory name"
  release_lane_game_api "$lane" >/dev/null || fail "lane $lane has no reviewed bridge API lane"
  release_lane_game_build "$lane" >/dev/null || fail "lane $lane has no reviewed game build"
  release_lane_steam_branch "$lane" >/dev/null || fail "lane $lane has no reviewed Steam branch"
done
# The merged floor is the LOWEST lane floor, never the newest: too high and the one payload refuses
# to load on the older branch whose lane it also carries.
[[ "$(release_payload_min_game_version "${known_lanes[@]}")" == "$(release_lane_game_floor public-beta)" ]] \
  || fail "the merged floor is not the lowest lane floor"
[[ "$(release_payload_min_game_version public-beta)" == "$(release_lane_game_floor public-beta)" ]] \
  || fail "a single-lane payload does not declare that lane's own floor"
[[ "$(release_payload_min_game_version public-beta beta-v113)" == v0.111.0 ]] \
  || fail "the beta lanes do not retain the older beta floor"
[[ "$(printf '%s\n' v9.10.2 v10.2.1 v9.99.99 | release_semver_tag_latest)" == "v10.2.1" ]] \
  || fail "tag semantic ordering does not preserve the v prefix"

# Throwaway publisher keys, generated for this run only.
pack_key="$fixture_root/pack-key.pem"
other_pack_key="$fixture_root/other-pack-key.pem"
small_pack_key="$fixture_root/small-pack-key.pem"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$pack_key" 2>/dev/null
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$other_pack_key" 2>/dev/null
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$small_pack_key" 2>/dev/null
# Every case runs pinned to the fixture key, as a release does; the unpinned path is checked on its own below.
COUCHCOOP_EXPECTED_PACK_FINGERPRINT="$(openssl pkey -in "$pack_key" -pubout -outform DER 2>/dev/null \
  | python3 -I -c 'import hashlib, sys; print(hashlib.sha256(sys.stdin.buffer.read()).hexdigest())')"
export COUCHCOOP_EXPECTED_PACK_FINGERPRINT

# A signed format 2 client pack, laid out as package-release.sh installs it: client-pack/manifest (the
# envelope, extensionless) and client-pack/<sha256>.pck.
make_client_pack() { # make_client_pack <root> <pack version> [key] [inner overrides JSON]
  local overrides="${4:-}"
  [[ -n "$overrides" ]] || overrides='{}'
  python3 -I "$repo_root/scripts/lib/client-pack-fixture.py" "$1/client-pack" "$2" "${3:-$pack_key}" "$overrides" >/dev/null
}

# The summary package-release.sh records as build-info.txt's clientPack.
client_pack_record() {
  python3 -I "$repo_root/scripts/verify-client-pack.py" "$1/client-pack" \
    | jq -c '{packVersion, sha256, publisherId, fingerprint}'
}

write_build_info() { # write_build_info <root> <version> <lane>...
  local root="$1" version="$2" lane
  shift 2
  # The pack is versioned with the release, so a build-info for another version needs its own pack.
  make_client_pack "$root" "$version"
  local references="{}"
  for lane in "$@"; do
    references="$(jq -n --argjson acc "$references" --arg lane "$lane" \
      --arg directory "$(release_lane_dir_name "$lane")" \
      --arg floor "$(release_lane_game_floor "$lane")" \
      '$acc + {($lane): {id: "FuYnAloft.Sts2.References", version: "0.0.0-fixture",
                         nugetContentHash: "fixture", gameBuild: $floor, minGameVersion: $floor,
                         bridgeGameApi: "v0", laneDirectory: $directory,
                         nugetLockSha256: "fixture"}}')"
  done
  jq -n --argjson references "$references" --arg version "$version" \
    --argjson clientPack "$(client_pack_record "$root")" '{
    schemaVersion: "couchcoop-release-build-info/v2",
    sourceCommit: "0000000000000000000000000000000000000000",
    tag: null,
    version: $version,
    dependencies: {
      spirectl: "0000000000000000000000000000000000000001",
      godotScenewire: "0000000000000000000000000000000000000002",
      godotSceneWeb: "0000000000000000000000000000000000000003",
      godotCouchClient: "0000000000000000000000000000000000000000000000000000000000000004",
      betterTouch: "0000000000000000000000000000000000000000000000000000000000000005",
      sts2References: $references
    },
    clientPack: $clientPack
  }' > "$root/build-info.txt"
}

make_valid_payload() { # make_valid_payload <root> [lane]...
  local root="$1" file lane directory
  shift
  local lanes=("$@")
  [[ ${#lanes[@]} -gt 0 ]] || lanes=("${known_lanes[@]}")
  mkdir -p "$root/frontend-legacy" "$root/licenses/npm"
  bash "$repo_root/scripts/lib/hosted-web-fixture.sh" "$root/frontend"
  # The shared tree: byte-identical across lanes, so it ships once, at the payload root.
  for file in \
    LICENSE NOTICE THIRD_PARTY_NOTICES.md \
    couchcoop.dll CouchCoop.Mod.Contracts.dll \
    CouchCoop.MirrorProtocol.dll QRCoder.dll DeviceDetector.NET.dll LiteDB.dll \
    Microsoft.Extensions.DependencyInjection.Abstractions.dll Microsoft.Extensions.Logging.Abstractions.dll \
    System.Diagnostics.DiagnosticSource.dll YamlDotNet.dll; do
    printf 'fixture\n' > "$root/$file"
  done
  # One directory per lane, named by that lane's floor, holding only the lane-varying assemblies.
  for lane in "${lanes[@]}"; do
    directory="$(release_lane_dir_name "$lane")"
    mkdir -p "$root/lanes/$directory"
    for file in "${lane_assemblies[@]}"; do
      printf 'fixture %s\n' "$lane" > "$root/lanes/$directory/$file"
    done
    # The touch mod is built once, so every lane holds the same bytes.
    printf 'fixture touch mod\n' > "$root/lanes/$directory/$RELEASE_TOUCH_ASSEMBLY"
  done
  jq -n --arg min "$(release_payload_min_game_version "${lanes[@]}")" \
    '{version: "1.2.3", min_game_version: $min}' > "$root/couchcoop.json"
  write_build_info "$root" 1.2.3 "${lanes[@]}"
  printf '<!doctype html>\n' > "$root/frontend-legacy/index.html"
  printf '/legacy/app/index-fixture.js\n' > "$root/frontend-legacy/app-boot"
  # Vite's bundle directory, with one file of every kind it actually emits (`npx vite build` into a
  # scratch dir prints the real list). This fixture used to stop at `app-boot`, so the whole
  # `frontend-legacy/app/*` allowlist arm was never exercised by a valid payload — and the round that started
  # bundling the baked effect stills only found out at `package-release.sh --snapshot`, where the first
  # `.png` was rejected. A kind missing from here is a kind nothing tests.
  mkdir -p "$root/frontend-legacy/app"
  for file in index-fixture.js atlasBakeWorker-fixture.js index-fixture.css hb-gpu-fixture.wasm \
    card-ripple-fixture.png glow-rare-fixture.png glow-uncommon-fixture.png; do
    printf 'fixture\n' > "$root/frontend-legacy/app/$file"
  done
  # The new renderer: the client core the frontend build emits and the streaming seat's capture.
  mkdir -p "$root/frontend-legacy/app/render-stream" "$root/render-capture" "$root/licenses/render-capture"
  for file in rs_gsw_wasm_client.js rs_gsw_wasm_bg.wasm core-build; do
    printf 'fixture\n' > "$root/frontend-legacy/app/render-stream/$file"
  done
  mkdir -p "$root/render-capture/linux" "$root/render-capture/windows" "$root/licenses/render-capture/windows"
  for file in librender_stream_capture.so librender_stream_net.so libgrc_fmod.so; do
    printf '\177ELFfixture\n' > "$root/render-capture/linux/$file"
  done
  for engine_id in megadot-4.5.1-m12-9a404dfe megadot-4.5.1-m14-d5fc2677; do
    printf 'fixture\n' > "$root/render-capture/linux/calibration.$engine_id"
  done
  for os in linux windows macos; do
    mkdir -p "$root/render-capture/$os"
    printf 'fixture\n' > "$root/render-capture/$os/abi-table.godot-4.5.1-audio-driver"
  done
  printf 'fixture\n' > "$root/render-capture/linux/abi-table.godot-4.5.1-rendering-server"
  printf 'fixture\n' > "$root/render-capture/linux/abi-table.godot-4.7.2-custom_build-e8990dcbf06a-rendering-server"
  for file in render_stream_capture.dll render_stream_net.dll grc_fmod.dll; do
    printf 'MZfixture\n' > "$root/render-capture/windows/$file"
  done
  printf '[libraries]\nlinux.x86_64 = "librender_stream_capture.so"\n' > "$root/render-capture/linux/render_stream_capture.gdextension"
  printf '[libraries]\nwindows.x86_64 = "render_stream_capture.dll"\n' > "$root/render-capture/windows/render_stream_capture.gdextension"
  bash "$repo_root/scripts/test-build-render-capture-macos.sh" --fixture "$root/render-capture/macos"
  for file in linux/librender_stream_capture.so windows/render_stream_capture.dll macos/librender_stream_capture.dylib; do
    printf '\0GRC_EVIDENCE_DIR\0live-token\0live-track-\0derived-calibration.json\0' >> "$root/render-capture/$file"
  done
  for file in linux/librender_stream_net.so windows/render_stream_net.dll macos/librender_stream_net.dylib; do
    printf '\0live-cert-sha256\0' >> "$root/render-capture/$file"
  done
  rm "$root/render-capture/macos/build-info.txt"
  printf '[libraries]\nmacos.arm64 = "librender_stream_capture.dylib"\nmacos.x86_64 = "librender_stream_capture.dylib"\n' > "$root/render-capture/macos/render_stream_capture.gdextension"
  printf 'fixture\n' > "$root/render-capture/macos/abi-table.godot-4.5.1-rendering-server"
  for file in llvm-mingw-LICENSE.txt mingw-w64-runtime-COPYING.txt rust-std-MIT.txt; do
    printf 'fixture license\n' > "$root/licenses/render-capture/windows/$file"
  done
  for os in linux windows macos; do
    python3 -I "$repo_root/scripts/lib/couch-host-fixture.py" "$os" "$root/couch-host/$os"
    mkdir -p "$root/licenses/couch-host/$os"
    printf 'fixture license\n' > "$root/licenses/couch-host/$os/THIRD_PARTY_LICENSES.txt"
  done
  printf 'GDPC fixture\n' > "$root/couch-host/couch_host_ui.pck"
  printf 'fixture\n' > "$root/licenses/godot-couch-client-LICENSE"
  printf 'fixture\n' > "$root/licenses/godot-couch-client-NOTICE"
  mkdir -p "$root/licenses/render-capture/net"
  printf 'fixture notice\n' > "$root/licenses/render-capture/net/THIRD_PARTY_NOTICES.md"
  printf 'crate\tversion\tchosen_spdx\tlicense_filename\nring\t0.17.14\tApache-2.0 AND ISC\tring-0.17.14.txt\n' \
    > "$root/licenses/render-capture/net/manifest.tsv"
  printf 'fixture license\n' > "$root/licenses/render-capture/net/ring-0.17.14.txt"
  for file in Godot-gdextension-LICENSE.txt zlib-LICENSE zstd-LICENSE basis_universal-LICENSE astcenc-LICENSE.txt grc_fmod-NOTICE.txt; do
    printf 'fixture\n' > "$root/licenses/render-capture/$file"
  done
  for file in \
    FontAwesome-Free-6.7.2-LICENSE.txt FontAwesome-CC-BY-4.0.txt \
    QRCoder-1.6.0-MIT.txt DeviceDetector.NET-6.5.2-Apache-2.0.txt LiteDB-5.0.21-MIT.txt \
    Microsoft.Extensions.DependencyInjection.Abstractions-10.0.10-MIT.txt Microsoft.Extensions.Logging.Abstractions-10.0.10-MIT.txt \
    System.Diagnostics.DiagnosticSource-10.0.10-MIT.txt YamlDotNet-18.1.0-MIT.txt spirectl-LICENSE spirectl-NOTICE \
    godot-scenewire-LICENSE godot-scenewire-NOTICE godot-scene-web-LICENSE godot-scene-web-NOTICE \
    HarfBuzz-LICENSE Emscripten-LICENSE \
    OpenSans-LICENSE npm-dependencies.tsv; do
    printf 'fixture\n' > "$root/licenses/$file"
  done
  printf 'fixture\n' > "$root/licenses/npm/vue.LICENSE"
  mkdir -p "$root/licenses/msdf-generator"
  printf 'fixture notice\n' > "$root/licenses/msdf-generator/THIRD_PARTY_NOTICES.md"
  printf 'crate\tversion\tchosen_spdx\tlicense_filename\nexample\t1.0.0\tMIT\texample.LICENSE\n' \
    > "$root/licenses/msdf-generator/manifest.tsv"
  printf 'fixture license\n' > "$root/licenses/msdf-generator/example.LICENSE"
  printf 'fixture license\n' > "$root/licenses/sts2-better-touch-LICENSE"
}

# A copy of the valid payload, ready to be broken one way.
clone_payload() {
  local label="$1"
  local source="${2:-$valid}"
  local case_dir="$fixture_root/$label/couchcoop"
  mkdir -p "$(dirname "$case_dir")"
  cp -a "$source" "$case_dir"
  printf '%s\n' "$case_dir"
}

expect_reject() {
  local label="$1"
  shift
  if "$@" >"$fixture_root/$label.log" 2>&1; then
    echo "verifier unexpectedly accepted fixture: $label" >&2
    exit 1
  fi
}

expect_reject_saying() {
  local label="$1" needle="$2"
  shift 2
  expect_reject "$label" "$@"
  grep -q -- "$needle" "$fixture_root/$label.log" \
    || fail "$label was rejected, but not for '$needle': $(cat "$fixture_root/$label.log")"
}

# The reviewed full-release invocation: every lane named, plus --complete.
all_lane_args=()
for lane in "${known_lanes[@]}"; do all_lane_args+=(--lane "$lane"); done

valid="$fixture_root/valid/couchcoop"
make_valid_payload "$valid"
"$verifier" --payload "$valid" --version 1.2.3 "${all_lane_args[@]}" --complete >/dev/null
"$verifier" --payload "$valid" --version 1.2.3 "${all_lane_args[@]}" --complete --require-touch-mod >/dev/null
if [[ -n "${COUCHCOOP_TEST_MSDF_LICENSE_BUNDLE:-}" ]]; then
  real_bundle="$(clone_payload real-msdf-license-bundle)"
  rm -rf "$real_bundle/licenses/msdf-generator"
  mkdir -p "$real_bundle/licenses/msdf-generator"
  cp "$COUCHCOOP_TEST_MSDF_LICENSE_BUNDLE/THIRD_PARTY_NOTICES.md" \
    "$real_bundle/licenses/msdf-generator/THIRD_PARTY_NOTICES.md"
  cp "$COUCHCOOP_TEST_MSDF_LICENSE_BUNDLE/licenses/"* "$real_bundle/licenses/msdf-generator/"
  "$verifier" --payload "$real_bundle" --version 1.2.3 "${all_lane_args[@]}" --complete >/dev/null
fi

for artifact in source-map.pdb source-map.map Spirectl.Sts2.dll sts2.dll Sentry.dll unexpected.bin \
  hot-reload/CouchCoop.Mod.HotReload.dll \
  hot-reload/CouchCoop.Mod.dll \
  hot-reload/CouchCoop.Mod.Contracts.dll \
  hot-reload/CouchCoop.MirrorProtocol.dll \
  hot-reload/CouchCoop.Spirectl.dll; do
  case_dir="$(clone_payload "${artifact//./-}")"
  mkdir -p "$(dirname "$case_dir/$artifact")"
  printf 'forbidden\n' > "$case_dir/$artifact"
  expect_reject "${artifact//./-}" "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}"
done

empty_hot_reload="$(clone_payload empty-hot-reload)"
mkdir "$empty_hot_reload/hot-reload"
expect_reject empty-hot-reload "$verifier" --payload "$empty_hot_reload" --version 1.2.3 "${all_lane_args[@]}"

for symbol in \
  CouchCoopHotReloadProtocol \
  DescribeSpirectlHotReloadStatusJson \
  RequestSpirectlHotReloadJsonAsync; do
  case_dir="$(clone_payload "loader-${symbol}")"
  printf 'fixture %s\n' "$symbol" > "$case_dir/couchcoop.dll"
  expect_reject "loader-${symbol}" "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}"
done

missing_license="$(clone_payload missing-license)"
rm "$missing_license/NOTICE"
expect_reject missing-license "$verifier" --payload "$missing_license" --version 1.2.3 "${all_lane_args[@]}"

for icon_license in FontAwesome-Free-6.7.2-LICENSE.txt FontAwesome-CC-BY-4.0.txt; do
  missing_icon_license="$(clone_payload "missing-$icon_license")"
  rm "$missing_icon_license/licenses/$icon_license"
  expect_reject_saying "missing-$icon_license" "release payload is missing: licenses/$icon_license" \
    "$verifier" --payload "$missing_icon_license" --version 1.2.3 "${all_lane_args[@]}"
done

missing_msdf_license="$(clone_payload missing-msdf-license)"
rm "$missing_msdf_license/licenses/msdf-generator/example.LICENSE"
expect_reject_saying missing-msdf-license 'MSDF generator license text is missing' \
  "$verifier" --payload "$missing_msdf_license" --version 1.2.3 "${all_lane_args[@]}"

unlisted_msdf_license="$(clone_payload unlisted-msdf-license)"
printf 'extra\n' > "$unlisted_msdf_license/licenses/msdf-generator/extra.LICENSE"
expect_reject_saying unlisted-msdf-license 'license files disagree with manifest' \
  "$verifier" --payload "$unlisted_msdf_license" --version 1.2.3 "${all_lane_args[@]}"

# The net module (WebTransport and wss for the streaming seat) and its crate licences ship together.
missing_net_module="$(clone_payload missing-net-module)"
rm "$missing_net_module/render-capture/linux/librender_stream_net.so"
expect_reject_saying missing-net-module 'release payload is missing: render-capture/linux/librender_stream_net.so' \
  "$verifier" --payload "$missing_net_module" --version 1.2.3 "${all_lane_args[@]}"

missing_net_license="$(clone_payload missing-net-license)"
rm "$missing_net_license/licenses/render-capture/net/ring-0.17.14.txt"
expect_reject_saying missing-net-license 'Render-stream net module license text is missing' \
  "$verifier" --payload "$missing_net_license" --version 1.2.3 "${all_lane_args[@]}"

unlisted_net_license="$(clone_payload unlisted-net-license)"
printf 'extra\n' > "$unlisted_net_license/licenses/render-capture/net/extra.txt"
expect_reject_saying unlisted-net-license 'license files disagree with manifest' \
  "$verifier" --payload "$unlisted_net_license" --version 1.2.3 "${all_lane_args[@]}"

missing_net_manifest="$(clone_payload missing-net-manifest)"
rm "$missing_net_manifest/licenses/render-capture/net/manifest.tsv"
expect_reject_saying missing-net-manifest 'release payload is missing: licenses/render-capture/net/manifest.tsv' \
  "$verifier" --payload "$missing_net_manifest" --version 1.2.3 "${all_lane_args[@]}"

# ------------------------------------------------------------------------------------------------
# The merged layout: one payload, one lane directory per game branch, named by that lane's floor.
# ------------------------------------------------------------------------------------------------
# A lane assembly at the root is one lane's build sitting in the shared tree, which is the failure
# the whole layout exists to prevent.
for assembly in "${lane_assemblies[@]}"; do
  label="root-$assembly"
  case_dir="$(clone_payload "$label")"
  cp "$case_dir/lanes/$(release_lane_dir_name public-beta)/$assembly" "$case_dir/$assembly"
  expect_reject_saying "$label" 'lane assembly at its root' \
    "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}"
done

no_lanes="$(clone_payload no-lanes)"
rm -rf "$no_lanes/lanes"
expect_reject_saying no-lanes 'carries no lanes/' \
  "$verifier" --payload "$no_lanes" --version 1.2.3 "${all_lane_args[@]}"

unknown_lane_dir="$(clone_payload unknown-lane-dir)"
mkdir -p "$unknown_lane_dir/lanes/9.9.9"
for assembly in "${lane_assemblies[@]}"; do printf 'fixture\n' > "$unknown_lane_dir/lanes/9.9.9/$assembly"; done
expect_reject_saying unknown-lane-dir 'not a reviewed lane' \
  "$verifier" --payload "$unknown_lane_dir" --version 1.2.3 "${all_lane_args[@]}"

# A half-populated lane directory is worse than a missing lane: the selector picks it and the mod
# fails at load with a file-not-found nobody can act on.
incomplete_lane="$(clone_payload incomplete-lane)"
rm "$incomplete_lane/lanes/$(release_lane_dir_name public-beta)/CouchCoop.Spirectl.dll"
expect_reject_saying incomplete-lane 'is missing: CouchCoop.Spirectl.dll' \
  "$verifier" --payload "$incomplete_lane" --version 1.2.3 "${all_lane_args[@]}"

# Nothing but the lane assemblies may live under a lane directory -- above all a .json, which STS2
# would scan as a second mod manifest, and a *.deps.json, which is what would land there by accident.
for stray in CouchCoop.Mod.deps.json CouchCoop.Mod.runtimeconfig.json lane.json notes.txt; do
  label="lane-stray-$(printf '%s' "$stray" | tr '.' '-')"
  case_dir="$(clone_payload "$label")"
  printf 'fixture\n' > "$case_dir/lanes/$(release_lane_dir_name public-beta)/$stray"
  expect_reject "$label" "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}"
done

nested_lane="$(clone_payload nested-lane)"
mkdir -p "$nested_lane/lanes/$(release_lane_dir_name public-beta)/nested"
printf 'fixture\n' > "$nested_lane/lanes/$(release_lane_dir_name public-beta)/nested/CouchCoop.Mod.dll"
expect_reject_saying nested-lane 'not allowlisted' \
  "$verifier" --payload "$nested_lane" --version 1.2.3 "${all_lane_args[@]}"

# A deliberate single-lane build (COUCHCOOP_RELEASE_STS2_LANE) is valid; publishing one is not, and
# --complete is where the two part company.
single_lane="$fixture_root/single-lane/couchcoop"
make_valid_payload "$single_lane" public-beta
"$verifier" --payload "$single_lane" --version 1.2.3 --lane public-beta >/dev/null
expect_reject_saying single-lane-complete 'not complete' \
  "$verifier" --payload "$single_lane" --version 1.2.3 --lane public-beta --complete
expect_reject_saying single-lane-missing-lane 'does not carry the requested lane: beta-v113' \
  "$verifier" --payload "$single_lane" --version 1.2.3 --lane beta-v113
# A single-lane payload declares ITS lane's floor, not the release-wide one.
beta_only="$fixture_root/beta-only/couchcoop"
make_valid_payload "$beta_only" public-beta
"$verifier" --payload "$beta_only" --version 1.2.3 --lane public-beta >/dev/null
[[ "$(jq -r '.min_game_version' "$beta_only/couchcoop.json")" == "$(release_lane_game_floor public-beta)" ]] \
  || fail "the public-beta-only fixture does not declare the public-beta floor"

v113_only="$fixture_root/v113-only/couchcoop"
make_valid_payload "$v113_only" beta-v113
"$verifier" --payload "$v113_only" --version 1.2.3 --lane beta-v113 >/dev/null
[[ "$(jq -r '.min_game_version' "$v113_only/couchcoop.json")" == v0.113.0 ]] \
  || fail "the beta-v113-only fixture does not declare its floor"
expect_reject_saying v113-only-complete 'not complete' \
  "$verifier" --payload "$v113_only" --version 1.2.3 --lane beta-v113 --complete

# Regression: an archive retaining the retired lane is no longer a reviewed release payload.
retired_lane="$(clone_payload retired-lane)"
mkdir -p "$retired_lane/lanes/0.107.1"
for assembly in "${lane_assemblies[@]}"; do
  printf 'retired fixture\n' > "$retired_lane/lanes/0.107.1/$assembly"
done
expect_reject_saying retired-lane 'not a reviewed lane' \
  "$verifier" --payload "$retired_lane" --version 1.2.3 "${all_lane_args[@]}" --complete

expect_reject_saying unusable-requested-lane 'unusable lane name' \
  "$verifier" --payload "$valid" --version 1.2.3 --lane 'Not A Lane'
expect_reject_saying unreviewed-requested-lane 'unreviewed lane name' \
  "$verifier" --payload "$valid" --version 1.2.3 --lane experimental

# ------------------------------------------------------------------------------------------------
# build-info.txt: required, and the record the manifest and the lane directories are held to.
# ------------------------------------------------------------------------------------------------
missing_build_info="$(clone_payload missing-build-info)"
rm "$missing_build_info/build-info.txt"
expect_reject_saying missing-build-info 'missing: build-info.txt' \
  "$verifier" --payload "$missing_build_info" --version 1.2.3 "${all_lane_args[@]}"

# A .json in the payload root is scanned as a mod manifest by STS2, and Godot only hides a
# dot-prefixed file on Unix -- on Windows both of these would load as a manifest and fail with no id.
for stray in build-info.json .build-info.json extra.json; do
  label="stray$(printf '%s' "$stray" | tr '.' '-')"
  case_dir="$(clone_payload "$label")"
  cp "$case_dir/build-info.txt" "$case_dir/$stray"
  expect_reject_saying "$label" 'scans as a mod manifest' \
    "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}"
done

# ...and depth is no escape either, because the scan RECURSES. `frontend/.vite/manifest.json` is the
# one that actually shipped in 0.2.3 -- Vite wrote it, the allowlist waved it through on the belief
# that a dot-dir is hidden, and every Windows player's log carried a failed manifest load for it.
for stray in frontend/.vite/manifest.json frontend/extra.json frontend-legacy/app/chunk.json \
  "frontend/receiver/$(printf '%064d' 1)/build.json"; do
  label="nested-stray-$(printf '%s' "$stray" | tr './' '--')"
  case_dir="$(clone_payload "$label")"
  mkdir -p "$(dirname "$case_dir/$stray")"
  cp "$case_dir/build-info.txt" "$case_dir/$stray"
  expect_reject_saying "$label" 'scans as a mod manifest' \
    "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}"
done

# Keep the two pages separate and the receiver complete, including the transcoder.
web_cases=0
for missing in frontend/index.html frontend/offline-de.html frontend/assets/texts-zh-Hans-fixture.js frontend/sw.js frontend/headers.txt frontend/licenses.txt \
  frontend/assets/hosted-fixture.js "frontend/receiver/$(printf '%064d' 1)/basis-worker.js" \
  frontend-legacy/index.html frontend-legacy/app-boot; do
  label="missing-${missing//\//-}"
  bad="$(clone_payload "$label")"
  rm "$bad/$missing"
  expect_reject "$label" "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
  web_cases=$((web_cases+1))
done
for stray in frontend/app-boot frontend/app/legacy.js frontend-legacy/sw.js frontend-legacy/manifest.webmanifest \
    frontend/offline-xx.html frontend/assets/texts-xx-extra.js frontend/assets/scan-worker-extra.js frontend/assets/hosted-extra.js frontend/assets/nested/client-extra.js \
    frontend/receiver/latest/build.txt "frontend/receiver/$(printf '%064d' 2)/build.txt"; do
  label="extra-${stray//\//-}"
  bad="$(clone_payload "$label")"
  mkdir -p "$(dirname "$bad/$stray")"
  printf 'extra\n' > "$bad/$stray"
  expect_reject "$label" "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
  web_cases=$((web_cases+1))
done
bad="$(clone_payload empty-web-licenses)"
: > "$bad/frontend/licenses.txt"
expect_reject_saying empty-web-licenses 'missing: frontend/licenses.txt' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
web_cases=$((web_cases+1))

# The bundle directory stays a FLAT list of the kinds Vite emits. `.png` belongs, but only for the
# effect stills NAMED in the allowlist: shipping official game art is a one-off exception, so a
# fourth image must fail here rather than inherit the first three's permission. An arbitrary
# extension does not belong either, and neither does a subdirectory -- the arm is one level deep on
# purpose, so a nested tree cannot ride in behind an allowed extension.
# The capture's directory accepts only named binaries/descriptors and reviewed lane records; a stray
# `.json` calibration would also be read as a manifest and is refused.
for stray in frontend-legacy/app/notes.txt frontend-legacy/app/nested/card-ripple-fixture.png \
  frontend-legacy/app/kitten-fixture.png frontend-legacy/app/card-ripple.png \
  frontend-legacy/app/render-stream/extra.js render-capture/notes.txt; do
  label="app-dir-$(printf '%s' "$stray" | tr './' '--')"
  case_dir="$(clone_payload "$label")"
  mkdir -p "$(dirname "$case_dir/$stray")"
  printf 'fixture\n' > "$case_dir/$stray"
  expect_reject_saying "$label" 'not allowlisted' \
    "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}"
done

# The pre-merge shape: one {lane, id, version} object. It can only ever describe one lane, so a
# payload still carrying it must fail rather than be read as "the lane it happens to name".
v1_build_info="$(clone_payload v1-build-info)"
jq '.schemaVersion = "couchcoop-release-build-info/v1"
    | .dependencies.sts2References = {lane: "public-beta", id: "FuYnAloft.Sts2.References", version: "0.0.0-fixture"}' \
  "$valid/build-info.txt" > "$v1_build_info/build-info.txt"
expect_reject_saying v1-build-info 'build-info.txt is invalid' \
  "$verifier" --payload "$v1_build_info" --version 1.2.3 "${all_lane_args[@]}"

missing_scenewire_record="$(clone_payload missing-scenewire-record)"
jq 'del(.dependencies.godotScenewire)' "$valid/build-info.txt" > "$missing_scenewire_record/build-info.txt"
expect_reject_saying missing-scenewire-record 'build-info.txt is invalid' \
  "$verifier" --payload "$missing_scenewire_record" --version 1.2.3 "${all_lane_args[@]}"

legacy_renderer="$(clone_payload legacy-renderer "$missing_scenewire_record")"
rm "$legacy_renderer/licenses/"godot-scenewire-{LICENSE,NOTICE}
# The one-renderer shape predates only the renderer split, not the client pack: it still records the
# Couch Client commit, and without one it fails like any other payload.
jq -e '.dependencies.godotCouchClient | test("^[a-f0-9]{64}$")' "$legacy_renderer/build-info.txt" >/dev/null \
  || fail "the legacy renderer fixture must still record godotCouchClient"
"$verifier" --payload "$legacy_renderer" --version 1.2.3 "${all_lane_args[@]}" --complete >/dev/null
bad="$(clone_payload legacy-renderer-no-couch-client "$legacy_renderer")"
jq 'del(.dependencies.godotCouchClient)' "$legacy_renderer/build-info.txt" > "$bad/build-info.txt"
expect_reject_saying legacy-renderer-no-couch-client 'no valid godotCouchClient commit' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}" --complete

for file in godot-scenewire-LICENSE godot-scenewire-NOTICE; do
  bad="$(clone_payload "missing-$file")"
  rm "$bad/licenses/$file"
  expect_reject_saying "missing-$file" "release payload is missing: licenses/$file" \
    "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
done

missing_lane_record="$(clone_payload missing-lane-record)"
write_build_info "$missing_lane_record" 1.2.3 public-beta
expect_reject_saying missing-lane-record 'do not match the shipped lanes' \
  "$verifier" --payload "$missing_lane_record" --version 1.2.3 "${all_lane_args[@]}"

unreviewed_lane="$(clone_payload unreviewed-lane)"
jq '.dependencies.sts2References |= (. + {experimental: (."public-beta")})' "$valid/build-info.txt" \
  > "$unreviewed_lane/build-info.txt"
expect_reject_saying unreviewed-lane 'unreviewed lane: experimental' \
  "$verifier" --payload "$unreviewed_lane" --version 1.2.3 "${all_lane_args[@]}"

wrong_lane_directory="$(clone_payload wrong-lane-directory)"
jq '.dependencies.sts2References["public-beta"].laneDirectory = "0.99.9"' "$valid/build-info.txt" \
  > "$wrong_lane_directory/build-info.txt"
expect_reject_saying wrong-lane-directory 'somewhere other than lanes/' \
  "$verifier" --payload "$wrong_lane_directory" --version 1.2.3 "${all_lane_args[@]}"

wrong_lane_floor="$(clone_payload wrong-lane-floor)"
jq '.dependencies.sts2References["public-beta"].minGameVersion = "v0.99.9"' "$valid/build-info.txt" \
  > "$wrong_lane_floor/build-info.txt"
expect_reject_saying wrong-lane-floor 'not the reviewed' \
  "$verifier" --payload "$wrong_lane_floor" --version 1.2.3 "${all_lane_args[@]}"

wrong_build_info_version="$(clone_payload wrong-build-info-version)"
write_build_info "$wrong_build_info_version" 9.9.9 "${known_lanes[@]}"
expect_reject_saying wrong-build-info-version "build-info.txt version is '9.9.9'" \
  "$verifier" --payload "$wrong_build_info_version" --version 1.2.3 "${all_lane_args[@]}"

wrong_manifest_version="$(clone_payload wrong-manifest-version)"
printf '{"version":"9.9.9"}\n' > "$wrong_manifest_version/couchcoop.json"
expect_reject wrong-manifest-version "$verifier" --payload "$wrong_manifest_version" --version 1.2.3 "${all_lane_args[@]}"

# ------------------------------------------------------------------------------------------------
# min_game_version: the LOWEST floor among the lanes the payload carries, and never a value the game
# cannot parse. GAME_VERSION_INVALID fails the mod on EVERY game build, so a malformed floor is
# worse than no floor at all -- and a floor that is too HIGH makes the one merged payload refuse to
# load on the older branch whose lane it is carrying.
# ------------------------------------------------------------------------------------------------
no_floor="$(clone_payload no-floor)"
jq 'del(.min_game_version)' "$valid/couchcoop.json" > "$no_floor/couchcoop.json"
expect_reject_saying no-floor "min_game_version is 'unset'" \
  "$verifier" --payload "$no_floor" --version 1.2.3 "${all_lane_args[@]}"

malformed_floor="$(clone_payload malformed-floor)"
jq '.min_game_version = "0.111"' "$valid/couchcoop.json" > "$malformed_floor/couchcoop.json"
expect_reject_saying malformed-floor 'does not parse as' \
  "$verifier" --payload "$malformed_floor" --version 1.2.3 "${all_lane_args[@]}"

newest_floor="$(clone_payload newest-floor)"
jq --arg floor "$(release_lane_game_floor beta-v113)" '.min_game_version = $floor' \
  "$valid/couchcoop.json" > "$newest_floor/couchcoop.json"
expect_reject_saying newest-floor "require '$(release_lane_game_floor public-beta)'" \
  "$verifier" --payload "$newest_floor" --version 1.2.3 "${all_lane_args[@]}"

# ------------------------------------------------------------------------------------------------
# The included copy of the touch mod: the same release build in every lane, with its licence and the
# commit it was built from -- or, for a release from before it, none of the three.
# ------------------------------------------------------------------------------------------------
touch_lane_copy="lanes/$(release_lane_dir_name public-beta)/$RELEASE_TOUCH_ASSEMBLY"
expect_touch_reject() { # <label> <needle> <payload> [verifier args]...
  local label="$1" needle="$2" case_dir="$3"
  shift 3
  expect_reject_saying "$label" "$needle" \
    "$verifier" --payload "$case_dir" --version 1.2.3 "${all_lane_args[@]}" "$@"
}
set_touch_commit() { # <payload> <jq expression for dependencies.betterTouch>
  jq ".dependencies.betterTouch = $2" "$valid/build-info.txt" > "$1/build-info.txt"
}

before_touch="$(clone_payload before-touch-mod)"
rm "$before_touch/licenses/sts2-better-touch-LICENSE" "$before_touch"/lanes/*/"$RELEASE_TOUCH_ASSEMBLY"
jq 'del(.dependencies.betterTouch)' "$valid/build-info.txt" > "$before_touch/build-info.txt"
"$verifier" --payload "$before_touch" --version 1.2.3 "${all_lane_args[@]}" --complete >/dev/null
expect_touch_reject touch-required 'require-touch-mod asks for the touch mod' "$before_touch" --require-touch-mod

sha1_touch="$(clone_payload touch-sha1-commit)"
set_touch_commit "$sha1_touch" '"0000000000000000000000000000000000000005"'
"$verifier" --payload "$sha1_touch" --version 1.2.3 "${all_lane_args[@]}" --require-touch-mod >/dev/null

bad="$(clone_payload touch-missing-in-one-lane)"
rm "$bad/$touch_lane_copy"
expect_touch_reject touch-missing-in-one-lane "is missing: $RELEASE_TOUCH_ASSEMBLY" "$bad"

bad="$(clone_payload touch-differs-between-lanes)"
printf 'another build\n' > "$bad/$touch_lane_copy"
expect_touch_reject touch-differs-between-lanes 'different builds' "$bad"

for touch_copy in "$RELEASE_TOUCH_ASSEMBLY" "frontend/$RELEASE_TOUCH_ASSEMBLY" "lanes/$(release_lane_dir_name public-beta)/nested/$RELEASE_TOUCH_ASSEMBLY"; do
  label="touch-copy-$(printf '%s' "$touch_copy" | tr './' '--')"
  for source in "$valid" "$before_touch"; do
    bad="$(clone_payload "$label-${source%/couchcoop}" "$source")"
    mkdir -p "$(dirname "$bad/$touch_copy")"
    printf 'fixture touch mod\n' > "$bad/$touch_copy"
    expect_touch_reject "$label-${source%/couchcoop}" 'outside lanes/<floor>/' "$bad"
  done
done

for encoding in utf-8 utf-16-le; do
  bad="$(clone_payload "touch-development-$encoding")"
  for copy in "$bad"/lanes/*/"$RELEASE_TOUCH_ASSEMBLY"; do
    python3 -I -c 'import sys; open(sys.argv[1], "ab").write("BETTERTOUCH_RECORDER".encode(sys.argv[2]))' "$copy" "$encoding"
  done
  expect_touch_reject "touch-development-$encoding" 'holds development code' "$bad"
done

bad="$(clone_payload touch-no-licence)"
rm "$bad/licenses/sts2-better-touch-LICENSE"
expect_touch_reject touch-no-licence 'missing: licenses/sts2-better-touch-LICENSE' "$bad"
bad="$(clone_payload touch-licence-directory)"
rm "$bad/licenses/sts2-better-touch-LICENSE"
mkdir "$bad/licenses/sts2-better-touch-LICENSE"
expect_touch_reject touch-licence-directory 'missing: licenses/sts2-better-touch-LICENSE' "$bad"
bad="$(clone_payload touch-commit-newline)"
jq '.dependencies.betterTouch += "\n"' "$valid/build-info.txt" > "$bad/build-info.txt"
expect_touch_reject touch-commit-newline 'no valid betterTouch commit' "$bad"

for commit in null 5 '""' '"0005"' '"000000000000000000000000000000000000000G"'; do
  bad="$(clone_payload "touch-bad-commit-${commit//\"/}")"
  set_touch_commit "$bad" "$commit"
  expect_touch_reject "touch-bad-commit-${commit//\"/}" 'no valid betterTouch commit' "$bad"
  expect_touch_reject "touch-bad-commit-required-${commit//\"/}" 'no valid betterTouch commit' "$bad" --require-touch-mod
done

bad="$(clone_payload touch-unrecorded)"
jq 'del(.dependencies.betterTouch)' "$valid/build-info.txt" > "$bad/build-info.txt"
expect_touch_reject touch-unrecorded 'records no betterTouch commit' "$bad"
unrecorded_touch="$bad"
bad="$(clone_payload touch-unrecorded-licence "$before_touch")"
printf 'fixture license\n' > "$bad/licenses/sts2-better-touch-LICENSE"
expect_touch_reject touch-unrecorded-licence 'records no betterTouch commit' "$bad"

# ------------------------------------------------------------------------------------------------
# Archive mode.
# ------------------------------------------------------------------------------------------------
valid_archive="$fixture_root/valid.zip"
(cd "$fixture_root/valid" && zip -X -q -r "$valid_archive" couchcoop)
"$verifier" --archive "$valid_archive" >/dev/null
"$verifier" --archive "$valid_archive" "${all_lane_args[@]}" --complete --version 1.2.3 >/dev/null

"$verifier" --archive "$valid_archive" --require-touch-mod >/dev/null
before_touch_archive="$fixture_root/before-touch-mod.zip"
(cd "$(dirname "$before_touch")" && zip -X -q -r "$before_touch_archive" couchcoop)
"$verifier" --archive "$before_touch_archive" "${all_lane_args[@]}" --complete --version 1.2.3 >/dev/null
expect_reject_saying touch-required-archive 'require-touch-mod asks for the touch mod' \
  "$verifier" --archive "$before_touch_archive" --require-touch-mod
(cd "$(dirname "$unrecorded_touch")" && zip -X -q -r "$fixture_root/touch-unrecorded.zip" couchcoop)
expect_reject_saying touch-unrecorded-archive 'records no betterTouch commit' \
  "$verifier" --archive "$fixture_root/touch-unrecorded.zip"
missing_checksum="$fixture_root/missing-entry.SHA256SUMS"
printf '%s  %s\n%s  %s\n' \
  "$(release_sha256 "$valid_archive")" "$(basename "$valid_archive")" \
  "$(release_sha256 "$valid_archive")" "not-present.zip" > "$missing_checksum"
expect_reject_saying checksum-missing-entry 'names missing file: not-present.zip' \
  "$verifier" --archive "$valid_archive" --checksums "$missing_checksum"
expect_reject_saying archive-wrong-version "build-info.txt version is '1.2.3'" \
  "$verifier" --archive "$valid_archive" --version 9.9.9

single_lane_archive="$fixture_root/single-lane.zip"
(cd "$fixture_root/single-lane" && zip -X -q -r "$single_lane_archive" couchcoop)
"$verifier" --archive "$single_lane_archive" --lane public-beta --version 1.2.3 >/dev/null
expect_reject_saying archive-incomplete 'not complete' \
  "$verifier" --archive "$single_lane_archive" --complete

# The contents manifest is no longer published, so the gate must be able to recompute it.
recomputed="$fixture_root/recomputed-contents.json"
"$verifier" --archive "$valid_archive" --emit-contents "$recomputed" >/dev/null
jq -e '
  .schemaVersion == "couchcoop-release-contents/v1"
  and (.files | length) > 20
  and all(.files[];
    (.path | startswith("couchcoop/"))
    and (.size | type == "number" and . > 0)
    and (.sha256 | test("^[0-9a-f]{64}$")))
' "$recomputed" >/dev/null || fail "recomputed contents manifest is not a valid v1 document"
for lane in "${known_lanes[@]}"; do
  jq -e --arg path "couchcoop/lanes/$(release_lane_dir_name "$lane")/CouchCoop.Mod.dll" \
    'any(.files[]; .path == $path)' "$recomputed" >/dev/null \
    || fail "recomputed contents manifest does not list the $lane assemblies"
done
diff -u \
  <(jq -r '.files[].path' "$recomputed" | LC_ALL=C sort) \
  <(unzip -Z1 "$valid_archive" | sed -n '/[^\/]$/p' | LC_ALL=C sort) \
  || fail "recomputed contents manifest does not list exactly the archive's files"
assert_sha="$(jq -r '.files[] | select(.path == "couchcoop/NOTICE") | .sha256' "$recomputed")"
[[ "$assert_sha" == "$(release_sha256 "$valid/NOTICE")" ]] \
  || fail "recomputed contents manifest hashed couchcoop/NOTICE wrong"

forbidden_loader_archive="$fixture_root/forbidden-loader-symbols.zip"
python3 - "$valid_archive" "$forbidden_loader_archive" <<'PY'
import sys
import zipfile

symbols = b"CouchCoopHotReloadProtocol DescribeSpirectlHotReloadStatusJson RequestSpirectlHotReloadJsonAsync"
with zipfile.ZipFile(sys.argv[1]) as source, zipfile.ZipFile(sys.argv[2], "w") as target:
    for info in source.infolist():
        contents = symbols if info.filename == "couchcoop/couchcoop.dll" else source.read(info.filename)
        target.writestr(info, contents)
PY
expect_reject forbidden-loader-symbols-archive "$verifier" --archive "$forbidden_loader_archive"

empty_hot_reload_archive="$fixture_root/empty-hot-reload.zip"
python3 - "$valid_archive" "$empty_hot_reload_archive" <<'PY'
import sys
import zipfile

with zipfile.ZipFile(sys.argv[1]) as source, zipfile.ZipFile(sys.argv[2], "w") as target:
    for info in source.infolist():
        target.writestr(info, source.read(info.filename))
    target.writestr("couchcoop/hot-reload/", "")
PY
expect_reject empty-hot-reload-archive "$verifier" --archive "$empty_hot_reload_archive"

for file in build-info.txt licenses/render-capture/{basis_universal-LICENSE,astcenc-LICENSE.txt}; do
  label="missing-$(basename "$file")-archive"
  incomplete_archive="$fixture_root/$label.zip"
  python3 - "$valid_archive" "$incomplete_archive" "$file" <<'PY'
import sys
import zipfile

with zipfile.ZipFile(sys.argv[1]) as source, zipfile.ZipFile(sys.argv[2], "w") as target:
    for info in source.infolist():
        if info.filename == f"couchcoop/{sys.argv[3]}":
            continue
        target.writestr(info, source.read(info.filename))
PY
  expect_reject_saying "$label" "missing: $file" "$verifier" --archive "$incomplete_archive"
done

# Extracting every entry IS the CRC check: a payload byte rewritten under the stored CRC must fail.
corrupt_archive="$fixture_root/corrupt-entry.zip"
python3 - "$valid_archive" "$corrupt_archive" <<'PY'
import sys
import zipfile

with zipfile.ZipFile(sys.argv[1]) as source, zipfile.ZipFile(sys.argv[2], "w", zipfile.ZIP_STORED) as target:
    for info in source.infolist():
        target.writestr(info.filename, source.read(info.filename))

with zipfile.ZipFile(sys.argv[2]) as archive:
    info = archive.getinfo("couchcoop/NOTICE")
    data_offset = info.header_offset + 30 + len(info.filename.encode()) + len(info.extra or b"")

with open(sys.argv[2], "r+b") as handle:
    handle.seek(data_offset)
    original = handle.read(1)
    handle.seek(data_offset)
    handle.write(bytes([original[0] ^ 0xFF]))
PY
expect_reject_saying corrupt-entry 'did not extract cleanly' "$verifier" --archive "$corrupt_archive"

traversal_archive="$fixture_root/traversal.zip"
python3 - "$traversal_archive" <<'PY'
import sys
import zipfile

with zipfile.ZipFile(sys.argv[1], "w") as archive:
    archive.writestr("couchcoop/../escape.txt", "escape")
PY
expect_reject traversal "$verifier" --archive "$traversal_archive"

# The uppercase-id case must not be an uppercase spelling of a shipped record: on a case-insensitive
# filesystem (macOS) writing it would overwrite the valid record and the verifier would see a valid name.
for path in render-capture/librender_stream_capture.so render-capture/linux/calibration \
  render-capture/linux/calibration.nightly render-capture/linux/calibration.0-operator \
  render-capture/windows/calibration.nightly render-capture/linux/calibration.stable \
  render-capture/windows/calibration.stable render-capture/linux/calibration.megadot-4.5.1-m12-9a404df \
  render-capture/linux/calibration.megadot-4.5.1-m12-ABCDEF12 \
  render-capture/windows/calibration.megadot-4.5.1-m12-e6ebf95c.source \
  render-capture/linux/calibration.extra/calibration.megadot-4.5.1-m12-9a404dfe \
  render-capture/linux/calibration.render-capture/windows/calibration.megadot-4.5.1-m12-9a404dfe \
  render-capture/windows/calibration.megadot-4.5.1-m12-e6ebf95c.json render-capture/windows/toolchain.json render-capture/windows/source-stamp \
  render-capture/linux/abi-table.godot-4.5.1-rendering-server.json render-capture/linux/abi-table.godot-4.5-rendering-server \
  render-capture/linux/abi-table.godot-4.7.2-custom_build-rendering-server render-capture/linux/abi-table.godot-4.7.2-other-e8990dcbf06a-rendering-server \
  render-capture/linux/abi-table.godot-4.5.1-audio-driver.json render-capture/linux/abi-table.godot-4.5-audio-driver \
  render-capture/windows/abi-table.godot-4.5.1-audio-driver-extra render-capture/macos/abi-table.godot-4.5.1-unknown \
  render-capture/windows/abi-table.nightly render-capture/abi-table.godot-4.5.1-rendering-server; do
  bad="$(clone_payload "capture-${path//\//-}")"
  mkdir -p "$(dirname "$bad/$path")"
  printf 'fixture\n' > "$bad/$path"
  expect_reject "forbidden-${path//\//-}" "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
done
# Only the hosted receiver loads the Basis transcoder. Never ship a second copy with the legacy page.
for file in basis_transcoder.wasm basis-worker.js; do
  bad="$(clone_payload "basis-$file")"
  printf 'fixture\n' > "$bad/frontend-legacy/app/render-stream/$file"
  expect_reject_saying "basis-$file" "release path is not allowlisted: frontend-legacy/app/render-stream/$file" \
    "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
done
bad="$(clone_payload missing-linux-records)"
rm "$bad"/render-capture/linux/calibration.*
expect_reject_saying missing-linux-records 'release payload is missing Linux capture calibration records' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
for engine_id in megadot-4.5.1-m12-9a404dfe megadot-4.5.1-m14-d5fc2677 megadot-4.6.0-m1-1234abcd; do
  one_record="$(clone_payload "linux-record-$engine_id")"
  rm "$one_record"/render-capture/linux/calibration.*
  printf 'fixture\n' > "$one_record/render-capture/linux/calibration.$engine_id"
  "$verifier" --payload "$one_record" --version 1.2.3 "${all_lane_args[@]}" >/dev/null
done
bad="$(clone_payload missing-windows-net)"
rm "$bad/render-capture/windows/render_stream_net.dll"
expect_reject missing-windows-net "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
for os in linux windows; do
  bad="$(clone_payload "wrong-$os-descriptor")"
  printf 'macos.x86_64 = "other"\n' >> "$bad/render-capture/$os/render_stream_capture.gdextension"
  expect_reject "wrong-$os-descriptor" "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
done
for lib in linux/librender_stream_capture.so linux/librender_stream_net.so windows/render_stream_capture.dll windows/render_stream_net.dll; do
  bad="$(clone_payload "magic-$(basename "$lib")")"
  printf 'invalid\n' > "$bad/render-capture/$lib"
  expect_reject "wrong-magic-${lib//\//-}" "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
done
native_dev_checks=0
for pair in linux/lib:so windows/:dll macos/lib:dylib; do
  stem="${pair%:*}render_stream_"
  for kind in capture net; do
    lib="render-capture/$stem$kind.${pair#*:}"
    label="on-${pair%%/*}-$kind"
    bad="$(clone_payload "$label")"
    if [[ "$kind" == capture ]]; then marker=perf-timeline.jsonl; else marker=wt-audio.json; fi
    printf '\0prefix%s-suffix\0' "$marker" >> "$bad/$lib"
    expect_reject_saying "$label" "found forbidden $kind marker $marker" \
      "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
    native_dev_checks=$((native_dev_checks + 1))
  done
done
bad="$(clone_payload capture-v2-sweep)"
printf '\0prefixv2_sweep_p95_ns-suffix\0' >> "$bad/render-capture/linux/librender_stream_capture.so"
expect_reject_saying capture-v2-sweep 'found forbidden capture marker v2_sweep_p95_ns' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
native_dev_checks=$((native_dev_checks + 1))
for kind in capture net; do
  label="missing-required-$kind-marker"
  bad="$(clone_payload "$label")"
  printf '\177ELFfixture\0' > "$bad/render-capture/linux/librender_stream_$kind.so"
  expect_reject_saying "$label" "missing required $kind marker" \
    "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
  native_dev_checks=$((native_dev_checks + 1))
done
valid_record="$(clone_payload valid-windows-record)"
printf 'fixture\n' > "$valid_record/render-capture/windows/calibration.megadot-4.5.1-m12-e6ebf95c"
"$verifier" --payload "$valid_record" --version 1.2.3 "${all_lane_args[@]}"
for name in librender_stream_capture.dylib librender_stream_net.dylib render_stream_capture.gdextension; do
  bad="$(clone_payload "missing-macos-$name")"
  rm "$bad/render-capture/macos/$name"
  expect_reject_saying "missing-macos-$name" "release payload is missing: render-capture/macos/$name" \
    "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}" --complete
done
for mode in missing homebrew identity unsigned; do
  bad="$(clone_payload "macos-$mode")"
  bash "$repo_root/scripts/test-build-render-capture-macos.sh" --fixture "$fixture_root/macho-$mode" "$mode"
  cp "$fixture_root/macho-$mode/"*.dylib "$bad/render-capture/macos/"
  expect_reject "macos-$mode" "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}" --complete
done
bad="$(clone_payload macos-descriptor)"
printf 'macos.x86_64 = "wrong.dylib"\n' >> "$bad/render-capture/macos/render_stream_capture.gdextension"
expect_reject_saying macos-descriptor 'invalid macos descriptor libraries' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
for arch in arm64 x86_64; do
  good="$(clone_payload "macos-record-$arch")"
  printf 'fixture\n' > "$good/render-capture/macos/calibration.megadot-4.5.1-m12-1234abcd"
  "$verifier" --payload "$good" --version 1.2.3 "${all_lane_args[@]}" --complete >/dev/null
done
bad="$(clone_payload missing-macos)"
rm -rf "$bad/render-capture/macos"
expect_reject_saying missing-macos 'release payload is missing: render-capture/macos/' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}" --complete
write_build_info "$bad" '1.2.3+snapshot.123456789abc' "${known_lanes[@]}"
jq '.version = "1.2.3+snapshot.123456789abc"' "$bad/couchcoop.json" > "$bad/manifest.tmp"
mv "$bad/manifest.tmp" "$bad/couchcoop.json"
"$verifier" --payload "$bad" --version '1.2.3+snapshot.123456789abc' "${all_lane_args[@]}" --complete >/dev/null
# The module is GSW code, while every FMOD SDK/runtime/bank basename is denied first.
good="$(clone_payload fmod-module)"
printf 'module fixture\n' > "$good/render-capture/macos/libgrc_fmod.dylib"
module_archive="$fixture_root/fmod-module.zip"
(cd "$(dirname "$good")" && zip -q -r "$module_archive" couchcoop)
"$verifier" --archive "$module_archive" --version 1.2.3 "${all_lane_args[@]}" --complete >/dev/null
for component in libfmod.so.14 fmod.h Master.bank LIBFMODSTUDIO.DYLIB FMOD.DLL \
  fmodstudio_license.txt fmod.hpp FMOD.CS fmod_studio_api.cs FMOD_vc.lib fmod_dsp.cs fmod_errors.cs \
  fsbank.dll Music.fsb; do
  bad="$(clone_payload "fmod-denied-$component")"
  printf 'forbidden\n' > "$bad/frontend-legacy/app/$component"
  denied_archive="$fixture_root/fmod-denied-$component.zip"
  (cd "$(dirname "$bad")" && zip -q -r "$denied_archive" couchcoop)
  expect_reject_saying "fmod-denied-$component" 'release contains a forbidden FMOD component:' \
    "$verifier" --archive "$denied_archive" --version 1.2.3 "${all_lane_args[@]}"
done
bad="$(clone_payload fmod-allowlist-priority)"
# This filename matches the frontend allowlist; the explicit deny must still win.
printf 'forbidden\n' > "$bad/frontend-legacy/app/libfmod-helper.js"
expect_reject_saying fmod-allowlist-priority 'release contains a forbidden FMOD component:' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
bad="$(clone_payload fmod-unexpected-module)"
printf 'unexpected module\n' > "$bad/render-capture/linux/libgrc_fmod2.so"
expect_reject_saying fmod-unexpected-module 'release path is not allowlisted: render-capture/linux/libgrc_fmod2.so' \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
for file in render-capture/linux/libgrc_fmod.so render-capture/windows/grc_fmod.dll \
  licenses/godot-scene-web-NOTICE licenses/render-capture/grc_fmod-NOTICE.txt; do
  bad="$(clone_payload "fmod-missing-$(basename "$file")")"
  rm "$bad/$file"
  expect_reject_saying "fmod-missing-$(basename "$file")" "release payload is missing: $file" \
    "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}"
done

# ------------------------------------------------------------------------------------------------
# The shared host library: every file by name, its format, its architectures and its exports. And the host
# dialog's pack beside it, by its one name.
# ------------------------------------------------------------------------------------------------
host_cases=0
host_reject() { # host_reject <label> <needle> <payload>
  expect_reject_saying "$1" "$2" "$verifier" --payload "$3" --version 1.2.3 "${all_lane_args[@]}" --complete
  host_cases=$((host_cases + 1))
}
for file in couch-host/linux/libcouch_host.so couch-host/windows/couch_host.dll couch-host/macos/libcouch_host.dylib \
  couch-host/couch_host_ui.pck licenses/couch-host/{linux,windows,macos}/THIRD_PARTY_LICENSES.txt licenses/godot-couch-client-{LICENSE,NOTICE}; do
  label="host-missing-${file//\//-}"
  bad="$(clone_payload "$label")"
  rm "$bad/$file"
  host_reject "$label" "release payload is missing: $file" "$bad"
  : > "$bad/$file"
  case "$file" in
    licenses/*|*.pck) host_reject "$label-empty" "release payload is missing: $file" "$bad" ;;
  esac
done
while IFS='|' read -r system mode needle; do
  bad="$(clone_payload "host-$system-$mode")"
  if [[ "$mode" == text ]]; then
    for file in "$bad/couch-host/$system/"*; do printf 'not a library\n' > "$file"; done
  else
    python3 -I "$repo_root/scripts/lib/couch-host-fixture.py" "$system" "$bad/couch-host/$system" "$mode"
  fi
  host_reject "host-$system-$mode" "$needle" "$bad"
done <<'CASES'
linux|text|expected an x86-64 ELF shared object
linux|wrong-arch|expected an x86-64 ELF shared object
linux|missing-export|missing exports: couch_host_abi_version
windows|text|expected a Windows x64 DLL
windows|wrong-arch|expected a Windows x64 DLL
windows|missing-export|missing exports: couch_host_abi_version
macos|text|expected a fat Mach-O with arm64 and x86_64 slices
macos|one-arch|expected exactly arm64 and x86_64 slices
macos|unsigned|missing LC_CODE_SIGNATURE
macos|missing-export|arm64: missing exports: couch_host_abi_version
macos|x86_64-missing-export|x86_64: missing exports: couch_host_abi_version
CASES
# Only the libraries and the one pack ship: the client's build also writes a Godot descriptor, which the mod does
# not use, and no other pack, script or extension may join them.
for extra in couch-host/linux/couch_host.gdextension couch-host/linux/couch_host.dll couch-host/linux/couch_host_ui.pck \
  couch-host/couch_host_ui2.pck couch-host/couch_host_ui.gd couch-host/couch_host_ui.gdc \
  couch-host/couch_host_ui.gdextension couch_host_ui.pck; do
  label="host-extra-${extra//\//-}"
  bad="$(clone_payload "$label")"
  printf 'fixture\n' > "$bad/$extra"
  host_reject "$label" "release path is not allowlisted: $extra" "$bad"
done
# The same gate reads the archive, and the zipped form of a valid payload passes it (the module cases above).
bad="$(clone_payload host-archive)"
python3 -I "$repo_root/scripts/lib/couch-host-fixture.py" linux "$bad/couch-host/linux" missing-export
host_archive="$fixture_root/host-archive.zip"
(cd "$(dirname "$bad")" && zip -q -r "$host_archive" couchcoop)
expect_reject_saying host-archive 'missing exports: couch_host_abi_version' \
  "$verifier" --archive "$host_archive" --version 1.2.3 "${all_lane_args[@]}" --complete
host_cases=$((host_cases + 1))

# ------------------------------------------------------------------------------------------------
# The native client pack.
# ------------------------------------------------------------------------------------------------
pack_dir() { printf '%s/client-pack\n' "$1"; }
pack_file() { find "$1/client-pack" -name '*.pck' | head -n 1; }
fingerprint="$(jq -r '.clientPack.fingerprint' "$valid/build-info.txt")"
[[ "$fingerprint" == "$COUCHCOOP_EXPECTED_PACK_FINGERPRINT" ]] || fail "fixture pack fingerprint is not the fixture key's"
env -u COUCHCOOP_EXPECTED_PACK_FINGERPRINT "$verifier" --payload "$valid" --version 1.2.3 "${all_lane_args[@]}" --complete 2>"$fixture_root/pack-note.log" >/dev/null
grep -qF 'COUCHCOOP_EXPECTED_PACK_FINGERPRINT unset' "$fixture_root/pack-note.log" \
  || fail "an unpinned pack check does not say so"
COUCHCOOP_EXPECTED_PACK_FINGERPRINT="$fingerprint" \
  "$verifier" --payload "$valid" --version 1.2.3 "${all_lane_args[@]}" --complete 2>"$fixture_root/pack-pinned.log" >/dev/null
! grep -qF 'COUCHCOOP_EXPECTED_PACK_FINGERPRINT unset' "$fixture_root/pack-pinned.log" \
  || fail "a pinned pack check still printed the unpinned note"
COUCHCOOP_EXPECTED_PACK_FINGERPRINT="$fingerprint" "$verifier" --archive "$valid_archive" >/dev/null 2>&1 \
  || fail "the pinned fingerprint was refused in archive mode"
pack_cases=0
expect_pack_reject() { # expect_pack_reject <label> <needle> <payload>
  expect_reject_saying "$1" "$2" "$verifier" --payload "$3" --version 1.2.3 "${all_lane_args[@]}" --complete
  pack_cases=$((pack_cases + 1))
}
bad="$(clone_payload pack-wrong-fingerprint)"
expect_reject_saying pack-wrong-fingerprint 'is not the expected' env \
  COUCHCOOP_EXPECTED_PACK_FINGERPRINT="$(printf '0%.0s' {1..64})" \
  "$verifier" --payload "$bad" --version 1.2.3 "${all_lane_args[@]}" --complete
pack_cases=$((pack_cases + 1))
bad="$(clone_payload pack-wrong-fingerprint-archive)"
(cd "$(dirname "$bad")" && zip -X -q -r "$fixture_root/pack-wrong-fingerprint.zip" couchcoop)
expect_reject_saying pack-wrong-fingerprint-archive 'is not the expected' env \
  COUCHCOOP_EXPECTED_PACK_FINGERPRINT="$(printf '0%.0s' {1..64})" \
  "$verifier" --archive "$fixture_root/pack-wrong-fingerprint.zip"
pack_cases=$((pack_cases + 1))
bad="$(clone_payload pack-tampered-manifest)"
python3 -I - "$(pack_dir "$bad")/manifest" <<'PYTAMPER'
import base64, json, sys
envelope = json.load(open(sys.argv[1]))
inner = json.loads(base64.b64decode(envelope["manifest"]))
inner["entry"] = "res://packs/couch-seat/other.tscn"
envelope["manifest"] = base64.b64encode(json.dumps(inner, separators=(",", ":")).encode()).decode()
json.dump(envelope, open(sys.argv[1], "w"))
PYTAMPER
expect_pack_reject pack-tampered-manifest 'signature does not verify' "$bad"
bad="$(clone_payload pack-other-signer)"
python3 -I - "$(pack_dir "$bad")/manifest" "$other_pack_key" <<'PYRESIGN'
import json, subprocess, sys
envelope = json.load(open(sys.argv[1]))
# The original signature under someone else's public key.
envelope["publicKeyPem"] = subprocess.run(["openssl", "pkey", "-in", sys.argv[2], "-pubout"],
                                          capture_output=True, check=True).stdout.decode()
json.dump(envelope, open(sys.argv[1], "w"))
PYRESIGN
expect_pack_reject pack-other-signer 'signature does not verify' "$bad"
bad="$(clone_payload pack-small-key)"
make_client_pack "$bad" 1.2.3 "$small_pack_key"
expect_pack_reject pack-small-key 'fewer than 3072 bits' "$bad"
bad="$(clone_payload pack-wrong-hash)"
printf 'GDPC fixture pacK\n' > "$(pack_file "$bad")"
expect_pack_reject pack-wrong-hash 'does not match its SHA-256' "$bad"
bad="$(clone_payload pack-wrong-size)"
printf 'extra\n' >> "$(pack_file "$bad")"
expect_pack_reject pack-wrong-size 'the manifest declares' "$bad"
bad="$(clone_payload pack-missing)"
rm "$(pack_file "$bad")"
expect_pack_reject pack-missing 'named by the manifest is missing' "$bad"
bad="$(clone_payload pack-missing-manifest)"
rm "$(pack_dir "$bad")/manifest"
expect_pack_reject pack-missing-manifest 'release payload is missing: client-pack/manifest' "$bad"
bad="$(clone_payload pack-extra-pck)"
printf 'stale\n' > "$(pack_dir "$bad")/$(printf 'a%.0s' {1..64}).pck"
expect_pack_reject pack-extra-pck 'holds files other than the manifest and its PCK' "$bad"
bad="$(clone_payload pack-extra-file)"
printf 'note\n' > "$(pack_dir "$bad")/README"
expect_pack_reject pack-extra-file 'not allowlisted: client-pack/README' "$bad"
bad="$(clone_payload pack-json-manifest)"
mv "$(pack_dir "$bad")/manifest" "$(pack_dir "$bad")/manifest.json"
expect_pack_reject pack-json-manifest 'scans as a mod manifest' "$bad"
bad="$(clone_payload pack-unrecorded)"
jq 'del(.clientPack)' "$valid/build-info.txt" > "$bad/build-info.txt"
expect_pack_reject pack-unrecorded 'clientPack does not describe the shipped client pack' "$bad"
bad="$(clone_payload pack-misrecorded)"
jq '.clientPack.publisherId = "couch-coop-dev"' "$valid/build-info.txt" > "$bad/build-info.txt"
expect_pack_reject pack-misrecorded 'clientPack does not describe the shipped client pack' "$bad"
bad="$(clone_payload pack-bad-couch-client)"
jq '.dependencies.godotCouchClient = "1234"' "$valid/build-info.txt" > "$bad/build-info.txt"
expect_pack_reject pack-bad-couch-client 'no valid godotCouchClient commit' "$bad"
# Signed by the pinned key, but refused by the app: the gate must refuse it too (docs/pack-format.md).
long_version="$(printf 'v%.0s' {1..65})"
while IFS='|' read -r label overrides; do
  bad="$(clone_payload "pack-inner-$label")"
  make_client_pack "$bad" 1.2.3 "$pack_key" "$overrides"
  expect_pack_reject "pack-inner-$label" 'inner manifest' "$bad"
done <<EOF
publisher-no-name|{"publisher":{"id":"couch-coop"}}
publisher-extra-field|{"publisher":{"id":"couch-coop","name":"Couch Co-op","extra":1}}
publisher-bad-id|{"publisher":{"id":"UPPER_BAD","name":"Couch Co-op"}}
publisher-long-id|{"publisher":{"id":"$(printf 'a%.0s' {1..65})","name":"Couch Co-op"}}
publisher-empty-name|{"publisher":{"id":"couch-coop","name":""}}
publisher-not-object|{"publisher":"couch-coop"}
float-format|{"format":2.0}
extra-key|{"extra":1}
missing-entry|{"entry":null}
empty-game|{"game":""}
long-version|{"packVersion":"$long_version"}
bad-pack-id|{"packId":"../bad"}
entry-outside-pack|{"entry":"res://wrong.tscn"}
entry-not-scene|{"entry":"res://packs/couch-seat/entry.gd"}
entry-dot-segment|{"entry":"res://packs/couch-seat/../x.tscn"}
core-api-reversed|{"coreApi":{"min":2,"max":1}}
core-api-bool|{"coreApi":{"min":true,"max":1}}
core-api-unsupported|{"coreApi":{"min":2,"max":3}}
render-stream-number|{"renderStream":[123]}
settings-not-list|{"settings":"not-a-list"}
settings-bad-type|{"settings":[{"key":"a","type":"text","label":"A","default":"x"}]}
settings-bad-range|{"settings":[{"key":"a","type":"range","label":"A","default":5,"min":0,"max":1,"step":1}]}
format-4|{"format":4}
format3-no-presets|{"format":3}
format2-with-presets|{"presets":[]}
format3-bad-group|{"format":3,"presets":[],"settings":[{"key":"a","type":"bool","label":"A","default":true,"group":"other"}]}
format3-preset-unknown-key|{"format":3,"presets":[{"id":"p","label":"P","values":{"b":true}}],"settings":[{"key":"a","type":"bool","label":"A","default":true}]}
EOF
# A format-3 pack with settings metadata and presets passes the gate, as the app accepts it.
good="$(clone_payload pack-format3)"
make_client_pack "$good" 1.2.3 "$pack_key" '{"format":3,"presets":[{"id":"quiet","label":"Quiet","values":{"a":false}}],"settings":[{"key":"a","type":"bool","label":"A","default":true,"group":"sound","impact":["battery"],"platforms":["native"],"help":"Plays sound effects."}]}'
jq --argjson clientPack "$(client_pack_record "$good")" '.clientPack = $clientPack' "$valid/build-info.txt" > "$good/build-info.txt"
"$verifier" --payload "$good" --version 1.2.3 "${all_lane_args[@]}" --complete >"$fixture_root/pack-format3.log" 2>&1 \
  || fail "a valid format-3 client pack was refused: $(tail -3 "$fixture_root/pack-format3.log")"
bad="$(clone_payload pack-non-ascii-key)"
python3 -I - "$(pack_dir "$bad")/manifest" <<'PYPEM'
import json, sys
envelope = json.load(open(sys.argv[1]))
lines = envelope["publicKeyPem"].splitlines()
lines[1] = "\u00e9" + lines[1][1:]
envelope["publicKeyPem"] = "\n".join(lines) + "\n"
json.dump(envelope, open(sys.argv[1], "w"))
PYPEM
expect_pack_reject pack-non-ascii-key 'publicKeyPem' "$bad"
grep -q Traceback "$fixture_root/pack-non-ascii-key.log" && fail "a non-ASCII public key crashed the verifier"
bad="$(clone_payload pack-noncanonical-base64)"
python3 -I - "$(pack_dir "$bad")/manifest" <<'PYB64'
import base64, json, sys
envelope = json.load(open(sys.argv[1]))
# The PEM body of an RSA-3072 SubjectPublicKeyInfo (422 bytes) ends in one padding character.
lines = envelope["publicKeyPem"].strip().splitlines()
value = lines[-2]
alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
data = value.rstrip("=")
if len(data) == len(value):
    sys.exit("fixture key body has no padding")
body = "".join(lines[1:-1])
# Same decoded bytes, different text: set unused trailing bits of the last data character.
for candidate in alphabet:
    variant = data[:-1] + candidate + value[len(data):]
    if variant != value and base64.b64decode(body[:-len(value)] + variant) == base64.b64decode(body):
        lines[-2] = variant
        envelope["publicKeyPem"] = "\n".join(lines) + "\n"
        break
else:
    sys.exit("no non-canonical variant")
json.dump(envelope, open(sys.argv[1], "w"))
PYB64
expect_pack_reject pack-noncanonical-base64 'not canonical base64' "$bad"
good="$(clone_payload pack-sha1-couch-client)"
jq '.dependencies.godotCouchClient = "0000000000000000000000000000000000000004"' "$valid/build-info.txt" > "$good/build-info.txt"
"$verifier" --payload "$good" --version 1.2.3 "${all_lane_args[@]}" --complete >/dev/null 2>&1 \
  || fail "a 40-digit godotCouchClient commit was refused"
echo "test-verify-release-archive: ok ($web_cases browser page cases, $native_dev_checks native development-path rejection cases, 21 FMOD cases, $host_cases host library cases, $pack_cases client pack rejection cases passed)"
