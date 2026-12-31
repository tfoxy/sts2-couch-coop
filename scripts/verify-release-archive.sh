#!/usr/bin/env bash
set -euo pipefail

# shellcheck source=lib/release-lanes.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib/release-lanes.sh"

usage() {
  cat >&2 <<'EOF'
usage: scripts/verify-release-archive.sh --payload <dir> --version <version> --lane <lane>...
                                         [--complete] [--require-touch-mod]
       scripts/verify-release-archive.sh --archive <zip> [--version <version>] [--lane <lane>]...
                                         [--complete] [--require-touch-mod] [--checksums <file>]
                                         [--emit-contents <file>]

Both modes run the same structural gate. Nothing outside the archive is required: the per-file
contents manifest is recomputed here rather than published as a release asset, and the build
metadata is read from the payload's own couchcoop/build-info.txt.

One payload carries every game lane, under couchcoop/lanes/<FLOOR>/ (bare MAJOR.MINOR.PATCH). Lane
expectations are explicit, never inferred from what happens to be in the zip:

  --lane <lane>   the payload MUST carry this lane; repeat for each one. Without it the gate only
                  checks that every lane present is a reviewed one — which is what a deliberate
                  single-lane local build (COUCHCOOP_RELEASE_STS2_LANE) produces.
  --complete      the payload must carry EXACTLY the reviewed lane set. This is the release gate: a
                  published archive that is missing a lane strands every player on that branch.

A payload whose build-info.txt names dependencies.betterTouch carries the included copy of the touch
mod: CouchCoop.BetterTouch.dll, the same release build in every lanes/<FLOOR>/, with its licence.
One that does not name it carries neither.

  --require-touch-mod  refuse a payload that does not name it. Packaging passes this; the other
                       callers also verify releases from before the touch mod shipped.

--emit-contents writes that recomputed manifest (couchcoop-release-contents/v1) for a reviewer who
wants one locally.

The native client pack in couchcoop/client-pack/ must verify (scripts/verify-client-pack.py). Set
COUCHCOOP_EXPECTED_PACK_FINGERPRINT to also require its publisher key fingerprint.
EOF
}

is_normalized_path() {
  local path="$1" part
  [[ -n "$path" && "$path" != /* && "$path" != *'\'* && "$path" != *'//'* ]] || return 1
  IFS='/' read -r -a parts <<< "$path"
  for part in "${parts[@]}"; do
    [[ -n "$part" && "$part" != '.' && "$part" != '..' ]] || return 1
  done
}

# Check basenames before any allowlist, including files under otherwise accepted frontend paths.
verify_no_fmod_component() {
  local leaf="${1%/}"
  leaf="${leaf##*/}"
  case "$(printf '%s' "$leaf" | LC_ALL=C tr '[:upper:]' '[:lower:]')" in
    libfmod*|fmod*.dll|fmodstudio*|fmod*.h|fmod*.hpp|fmod*.cs|*.bank|fmod*.lib|fsbank*|*.fsb)
      echo "release contains a forbidden FMOD component: $1" >&2
      return 1
      ;;
  esac
}

# The per-lane assemblies; scripts/lib/release-lanes.sh owns the list, so the gate and the packager
# cannot disagree about what is lane-varying.
lane_assemblies=()
while IFS= read -r assembly; do lane_assemblies+=("$assembly"); done < <(release_lane_assembly_names)

# Check the hosted client's whole inventory together. There must be one build of
# each asset and all five receiver files must belong to the same version.
verify_hosted_files() {
  python3 -I - "$1" <<'PY'
import re, sys

with open(sys.argv[1], encoding="utf-8") as paths:
    files = {path.rstrip("\n") for path in paths if path.startswith("frontend/")}
expected = {"frontend/" + name for name in (
    "index.html", "offline.html", "sw.js", "manifest.webmanifest", "headers.txt", "licenses.txt",
    "icons/icon-180.png", "icons/icon-192.png", "icons/icon-512.png",
)}
languages = ("de", "es-419", "es-ES", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "th", "tr", "zh-Hans")
expected.update(f"frontend/offline-{language}.html" for language in languages)
for asset in (*(f"texts-{language}.js" for language in languages), "hosted.js", "hosted.css", "couch_client_core_wasm_bg.wasm", "guest_validator.js",
              "guest_validator_bg.wasm", "predictor-worker.js", "client.js", "webtransport.js"):
    stem, ext = asset.split(".")
    pattern = rf"frontend/assets/{stem}-[A-Za-z0-9_-]+\.{ext}"
    matches = [path for path in files if re.fullmatch(pattern, path)]
    if len(matches) != 1:
        sys.exit(f"release needs exactly one hosted asset for {asset}")
    expected.add(matches[0])
receivers = {path.rsplit("/", 1)[0] for path in files
             if re.fullmatch(r"frontend/receiver/[0-9a-f]{64}/build\.txt", path)}
if len(receivers) != 1:
    sys.exit("release needs exactly one hosted receiver")
receiver = receivers.pop()
expected.update(f"{receiver}/{name}" for name in (
    "build.txt", "rs_gsw_wasm_client.js", "rs_gsw_wasm_bg.wasm", "basis-worker.js", "basis_transcoder.wasm",
))
if files - expected:
    sys.exit(f"release path is not allowlisted: {min(files - expected)}")
if expected - files:
    sys.exit(f"release payload is missing: {min(expected - files)}")
PY
}

is_allowed_payload_file() {
  local path="$1" leaf directory remainder assembly
  case "$path" in
    LICENSE|NOTICE|THIRD_PARTY_NOTICES.md|couchcoop.json|build-info.txt) return 0 ;;
    couchcoop.dll|CouchCoop.Mod.Contracts.dll|CouchCoop.MirrorProtocol.dll|QRCoder.dll|DeviceDetector.NET.dll|LiteDB.dll|Microsoft.Extensions.DependencyInjection.Abstractions.dll|Microsoft.Extensions.Logging.Abstractions.dll|System.Diagnostics.DiagnosticSource.dll|YamlDotNet.dll) return 0 ;;
    lanes/*)
      # Exactly the lane assemblies, exactly one directory deep, and only in a directory named after
      # a reviewed lane's floor. Nothing else may land here -- least of all a .json, which STS2 would
      # scan as a second mod manifest (it reads every *.json under a mod directory, recursively).
      leaf="${path#lanes/}"
      directory="${leaf%%/*}"
      remainder="${leaf#*/}"
      [[ "$directory" != "$leaf" && "$remainder" != */* && -n "$remainder" ]] || return 1
      release_lane_from_dir_name "$directory" >/dev/null || return 1
      for assembly in "${lane_assemblies[@]}" "$RELEASE_TOUCH_ASSEMBLY"; do
        [[ "$remainder" == "$assembly" ]] && return 0
      done
      return 1
      ;;
    frontend/*) return 0 ;; # Exact set checked by verify_hosted_files.
    frontend-legacy/index.html|frontend-legacy/app-boot) return 0 ;;
    # The native client pack: the extensionless signed manifest and the PCK named by its SHA-256.
    client-pack/manifest) return 0 ;;
    client-pack/*.pck)
      [[ "$path" =~ ^client-pack/[0-9a-f]{64}\.pck$ ]]
      return
      ;;
    licenses/FontAwesome-Free-6.7.2-LICENSE.txt|licenses/FontAwesome-CC-BY-4.0.txt|licenses/QRCoder-1.6.0-MIT.txt|licenses/DeviceDetector.NET-6.5.2-Apache-2.0.txt|licenses/LiteDB-5.0.21-MIT.txt|licenses/Microsoft.Extensions.DependencyInjection.Abstractions-10.0.10-MIT.txt|licenses/Microsoft.Extensions.Logging.Abstractions-10.0.10-MIT.txt|licenses/System.Diagnostics.DiagnosticSource-10.0.10-MIT.txt|licenses/YamlDotNet-18.1.0-MIT.txt|licenses/spirectl-LICENSE|licenses/spirectl-NOTICE|licenses/godot-scene-web-LICENSE|licenses/HarfBuzz-LICENSE|licenses/Emscripten-LICENSE|licenses/OpenSans-LICENSE|licenses/npm-dependencies.tsv) return 0 ;;
    licenses/godot-scenewire-LICENSE|licenses/godot-scenewire-NOTICE|licenses/godot-scene-web-NOTICE|licenses/sts2-better-touch-LICENSE) return 0 ;;
    render-capture/linux/libgrc_fmod.so|render-capture/windows/grc_fmod.dll|render-capture/macos/libgrc_fmod.dylib|licenses/render-capture/grc_fmod-NOTICE.txt) return 0 ;;
    couch-host/linux/libcouch_host.so|couch-host/windows/couch_host.dll|couch-host/macos/libcouch_host.dylib|couch-host/couch_host_ui.pck) return 0 ;;
    licenses/godot-couch-client-LICENSE|licenses/godot-couch-client-NOTICE) return 0 ;;
    licenses/couch-host/linux/THIRD_PARTY_LICENSES.txt|licenses/couch-host/windows/THIRD_PARTY_LICENSES.txt|licenses/couch-host/macos/THIRD_PARTY_LICENSES.txt) return 0 ;;
    render-capture/linux/librender_stream_capture.so|render-capture/linux/render_stream_capture.gdextension|render-capture/linux/librender_stream_net.so|render-capture/windows/render_stream_capture.dll|render-capture/windows/render_stream_capture.gdextension|render-capture/windows/render_stream_net.dll|render-capture/macos/librender_stream_capture.dylib|render-capture/macos/librender_stream_net.dylib|render-capture/macos/render_stream_capture.gdextension) return 0 ;;
    # Capture records are extensionless: STS2 scans every *.json as a mod manifest.
    render-capture/linux/calibration.*|render-capture/windows/calibration.*|render-capture/macos/calibration.*)
      # Archive verification is self-contained; accept the engine naming contract without a checkout.
      [[ "$path" =~ ^render-capture/(linux|windows|macos)/calibration\.megadot-[0-9]+\.[0-9]+\.[0-9]+-m[0-9]+-[0-9a-f]{8}$ ]]
      return
      ;;
    # Godot rendering and audio ABI tables, extensionless like the records. A fork's name has its build's commit.
    render-capture/linux/abi-table.*|render-capture/windows/abi-table.*|render-capture/macos/abi-table.*)
      [[ "$path" =~ ^render-capture/(linux|windows|macos)/abi-table\.godot-[0-9]+\.[0-9]+\.[0-9]+(-custom_build-[0-9a-f]{12})?-(rendering-server|audio-driver)$ ]]
      return
      ;;
    licenses/render-capture/windows/llvm-mingw-LICENSE.txt|licenses/render-capture/windows/mingw-w64-runtime-COPYING.txt|licenses/render-capture/windows/rust-std-MIT.txt) return 0 ;;
    licenses/render-capture/Godot-gdextension-LICENSE.txt|licenses/render-capture/zlib-LICENSE|licenses/render-capture/zstd-LICENSE|licenses/render-capture/basis_universal-LICENSE|licenses/render-capture/astcenc-LICENSE.txt) return 0 ;;
    # The new renderer's client core, emitted by the frontend build (renderStreamClientAssets). build.json is
    # served and shipped as the extensionless `core-build` for the same manifest reason.
    frontend-legacy/app/render-stream/rs_gsw_wasm_client.js|frontend-legacy/app/render-stream/rs_gsw_wasm_bg.wasm|frontend-legacy/app/render-stream/core-build) return 0 ;;
    licenses/npm/*.LICENSE)
      leaf="${path#licenses/npm/}"
      [[ "$leaf" != */* && -n "$leaf" ]]
      return
      ;;
    licenses/msdf-generator/*)
      leaf="${path#licenses/msdf-generator/}"
      [[ "$leaf" =~ ^[A-Za-z0-9][A-Za-z0-9._+-]*$ ]]
      return
      ;;
    # The net module's crate licences (scripts/render-capture-net-licenses.py), the MSDF bundle's format.
    licenses/render-capture/net/*)
      leaf="${path#licenses/render-capture/net/}"
      [[ "$leaf" =~ ^[A-Za-z0-9][A-Za-z0-9._+-]*$ ]]
      return
      ;;
    # Vite's bundle directory (`assetsDir: "app"`), one level deep, content-hashed names.
    frontend-legacy/app/*.js|frontend-legacy/app/*.css|frontend-legacy/app/*.wasm)
      leaf="${path#frontend-legacy/app/}"
      [[ "$leaf" != */* && -n "$leaf" ]]
      return
      ;;
    frontend-legacy/app/*.png)
      # The app BUNDLES images: the baked effect stills (frontend/src/assets/effects, see
      # bakedEffects.ts) are imported from TypeScript, so Vite emits them beside the js/css rather
      # than under frontend/icons/, where the unhashed PWA icons ship.
      #
      # Named ONE BY ONE rather than allowed by extension. Shipping official STS2 art is a deliberate,
      # maintainer-approved exception to this repo's artifact policy (frontend/src/assets/effects/README.md
      # says so, and says nothing else may grow on that precedent), so the release gate should be the
      # place that notices a FOURTH image appearing in the bundle — not wave it through because the
      # first three taught it to accept `.png`. Vite content-hashes the name, so only the stem can be
      # pinned: a re-bake changes `-<hash>` and must not need an edit here. Adding an image is a
      # one-line change to this list, made on purpose.
      leaf="${path#frontend-legacy/app/}"
      [[ "$leaf" =~ ^(card-ripple|glow-rare|glow-uncommon)-[A-Za-z0-9_-]+\.png$ ]]
      return
      ;;
    *) return 1 ;;
  esac
}

# The shared tree. Every one of these is byte-identical across lanes -- packaging asserts that and
# fails the build rather than letting a lane-varying file leak in here.
required_files=(
  LICENSE
  NOTICE
  THIRD_PARTY_NOTICES.md
  couchcoop.json
  build-info.txt
  couchcoop.dll
  CouchCoop.Mod.Contracts.dll
  CouchCoop.MirrorProtocol.dll
  QRCoder.dll
  DeviceDetector.NET.dll
  LiteDB.dll
  Microsoft.Extensions.DependencyInjection.Abstractions.dll
  Microsoft.Extensions.Logging.Abstractions.dll
  System.Diagnostics.DiagnosticSource.dll
  YamlDotNet.dll
  frontend-legacy/index.html
  frontend-legacy/app-boot
  client-pack/manifest
  frontend-legacy/app/render-stream/rs_gsw_wasm_client.js
  frontend-legacy/app/render-stream/rs_gsw_wasm_bg.wasm
  frontend-legacy/app/render-stream/core-build
  render-capture/linux/librender_stream_capture.so
  render-capture/linux/render_stream_capture.gdextension
  render-capture/linux/librender_stream_net.so
  render-capture/linux/libgrc_fmod.so
  render-capture/windows/render_stream_capture.dll
  render-capture/windows/render_stream_capture.gdextension
  render-capture/windows/render_stream_net.dll
  render-capture/windows/grc_fmod.dll
  couch-host/linux/libcouch_host.so
  couch-host/windows/couch_host.dll
  couch-host/couch_host_ui.pck
  licenses/couch-host/linux/THIRD_PARTY_LICENSES.txt
  licenses/couch-host/windows/THIRD_PARTY_LICENSES.txt
  licenses/godot-couch-client-LICENSE
  licenses/godot-couch-client-NOTICE
  licenses/render-capture/grc_fmod-NOTICE.txt
  licenses/render-capture/windows/llvm-mingw-LICENSE.txt
  licenses/render-capture/windows/mingw-w64-runtime-COPYING.txt
  licenses/render-capture/windows/rust-std-MIT.txt
  licenses/render-capture/net/THIRD_PARTY_NOTICES.md
  licenses/render-capture/net/manifest.tsv
  licenses/render-capture/Godot-gdextension-LICENSE.txt
  licenses/render-capture/zlib-LICENSE
  licenses/render-capture/zstd-LICENSE
  licenses/render-capture/basis_universal-LICENSE
  licenses/render-capture/astcenc-LICENSE.txt
  licenses/FontAwesome-Free-6.7.2-LICENSE.txt
  licenses/FontAwesome-CC-BY-4.0.txt
  licenses/QRCoder-1.6.0-MIT.txt
  licenses/DeviceDetector.NET-6.5.2-Apache-2.0.txt
  licenses/LiteDB-5.0.21-MIT.txt
  licenses/Microsoft.Extensions.DependencyInjection.Abstractions-10.0.10-MIT.txt
  licenses/Microsoft.Extensions.Logging.Abstractions-10.0.10-MIT.txt
  licenses/System.Diagnostics.DiagnosticSource-10.0.10-MIT.txt
  licenses/YamlDotNet-18.1.0-MIT.txt
  licenses/spirectl-LICENSE
  licenses/spirectl-NOTICE
  licenses/godot-scene-web-LICENSE
  licenses/godot-scene-web-NOTICE
  licenses/HarfBuzz-LICENSE
  licenses/Emscripten-LICENSE
  licenses/OpenSans-LICENSE
  licenses/npm-dependencies.tsv
  licenses/msdf-generator/THIRD_PARTY_NOTICES.md
  licenses/msdf-generator/manifest.tsv
)

# The lane directory names present in a payload, one per line, sorted. Reads the payload's own file
# list -- the lane table IS the directory layout, so there is nothing else to read it from.
payload_lane_directories() {
  sed -n 's#^lanes/\([^/][^/]*\)/.*#\1#p' "$1" | LC_ALL=C sort -u
}

# A crate licence bundle: manifest.tsv (crate, version, chosen_spdx, license_filename), one non-empty licence file per
# row, THIRD_PARTY_NOTICES.md, and nothing else. Two ship: the MSDF generator's (from godot-scene-web) and the
# render-stream net module's (scripts/render-capture-net-licenses.py).
verify_crate_license_bundle() {
  local bundle="$1" label="$2" manifest="$1/manifest.tsv"
  local crate version chosen_spdx license_filename header
  local referenced="$tmp_dir/crate-license-references.txt"
  local shipped="$tmp_dir/crate-license-shipped.txt"
  header="$(head -n 1 "$manifest")"
  [[ "$header" == $'crate\tversion\tchosen_spdx\tlicense_filename' ]] || {
    echo "$label license manifest has an invalid header" >&2
    return 1
  }
  : > "$referenced"
  while IFS=$'\t' read -r crate version chosen_spdx license_filename; do
    [[ -n "$crate" ]] || continue
    [[ "$crate" =~ ^[A-Za-z0-9][A-Za-z0-9_-]*$ && "$version" =~ ^[0-9][A-Za-z0-9.+_-]*$ \
      && -n "$chosen_spdx" && "$license_filename" =~ ^[A-Za-z0-9][A-Za-z0-9._+-]*$ ]] || {
      echo "$label license manifest has an invalid row" >&2
      return 1
    }
    [[ -s "$bundle/$license_filename" ]] || {
      echo "$label license text is missing or empty: $license_filename" >&2
      return 1
    }
    printf '%s\n' "$license_filename" >> "$referenced"
  done < <(tail -n +2 "$manifest")
  [[ -s "$referenced" && -s "$bundle/THIRD_PARTY_NOTICES.md" ]] || {
    echo "$label license bundle is empty" >&2
    return 1
  }
  # Basenames without GNU find's -printf: the macOS check runs this with BSD find.
  find "$bundle" -maxdepth 1 -type f -exec basename {} \; \
    | sed '/^manifest\.tsv$/d; /^THIRD_PARTY_NOTICES\.md$/d' \
    | LC_ALL=C sort > "$shipped"
  diff <(LC_ALL=C sort -u "$referenced") "$shipped" >/dev/null || {
    echo "$label license files disagree with manifest" >&2
    return 1
  }
}

verify_capture_dev_paths() {
  local root="$1/render-capture" library kind rule_kind rule marker status problem rules
  rules="$(dirname "${BASH_SOURCE[0]}")/lib/release-native-dev-markers.txt"
  local libraries=(linux/librender_stream_capture.so linux/librender_stream_net.so
    windows/render_stream_capture.dll windows/render_stream_net.dll)
  if [[ -d "$root/macos" ]]; then
    libraries+=(macos/librender_stream_capture.dylib macos/librender_stream_net.dylib)
  fi
  for library in "${libraries[@]}"; do
    case "$library" in
      *render_stream_capture.*) kind=capture ;;
      *) kind=net ;;
    esac
    while read -r rule_kind rule marker; do
      [[ "$rule_kind" == "$kind" && ( "$rule" == required || "$rule" == forbidden ) ]] || continue
      status=0
      LC_ALL=C grep -aFq -- "$marker" "$root/$library" || status=$?
      (( status <= 1 )) || return "$status"
      case "$rule:$status" in
        required:1) problem='missing required' ;;
        forbidden:0) problem='found forbidden' ;;
        *) continue ;;
      esac
      printf 'render-capture/%s: %s %s marker %s\n' "$library" "$problem" "$kind" "$marker" >&2
      return 1
    done < "$rules"
  done
}

verify_capture_binaries() {
  python3 -I - "$1" "$require_complete" "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib" <<'PYCAPTURE' || return
from pathlib import Path
import json, re, sys
sys.path.insert(0, sys.argv[3])
from importlib import import_module
macos = import_module("render-capture-macos")
root = Path(sys.argv[1]) / 'render-capture'
for os, names, magic in (
    ('linux', ('librender_stream_capture.so', 'librender_stream_net.so'), b'\x7fELF'),
    ('windows', ('render_stream_capture.dll', 'render_stream_net.dll'), b'MZ'),
):
    descriptor = (root / os / 'render_stream_capture.gdextension').read_text()
    section = None
    libraries = []
    for raw in descriptor.splitlines():
        line = raw.split(';', 1)[0].strip()
        if line.startswith('['):
            section = line
        elif section == '[libraries]' and line:
            libraries.append(line)
    if libraries != [f'{os}.x86_64 = "{names[0]}"']:
        sys.exit(f'render capture: invalid {os} descriptor libraries')
    for name in names:
        with (root / os / name).open('rb') as f:
            if f.read(len(magic)) != magic:
                sys.exit(f'render capture: wrong binary magic: {os}/{name}')
mac_root = root / 'macos'
info = json.loads((root.parent / 'build-info.txt').read_text())
if sys.argv[2] == '1' and '+snapshot.' not in info['version'] and not mac_root.is_dir():
    sys.exit('release payload is missing: render-capture/macos/')
if mac_root.is_dir():
    descriptor = (mac_root / 'render_stream_capture.gdextension').read_text()
    section, libraries = None, []
    for raw in descriptor.splitlines():
        line = raw.split(';', 1)[0].strip()
        if line.startswith('['):
            section = line
        elif section == '[libraries]' and line:
            libraries.append(line)
    if sorted(libraries) != [f'macos.{arch} = "librender_stream_capture.dylib"' for arch in ('arm64', 'x86_64')]:
        sys.exit('render capture: invalid macos descriptor libraries')
    for name in ('librender_stream_capture.dylib', 'librender_stream_net.dylib'):
        macos.verify(mac_root / name)

PYCAPTURE
  verify_capture_dev_paths "$1"
}

# The shared host library of each system: format, both macOS architectures, the C ABI's exports, and the
# licence texts that travel with it. The host dialog's pack sits beside them, one for every system.
verify_host_libraries() {
  local payload="$1" system library license
  local systems=(linux:libcouch_host.so windows:couch_host.dll)
  if [[ -e "$payload/couch-host/macos" || -d "$payload/render-capture/macos" ]]; then
    systems+=(macos:libcouch_host.dylib)
  fi
  for license in licenses/godot-couch-client-LICENSE licenses/godot-couch-client-NOTICE; do
    [[ -s "$payload/$license" ]] || { echo "release payload is missing: $license" >&2; return 1; }
  done
  [[ -s "$payload/couch-host/couch_host_ui.pck" ]] || {
    echo "release payload is missing: couch-host/couch_host_ui.pck" >&2; return 1;
  }
  for library in "${systems[@]}"; do
    system="${library%%:*}"
    library="couch-host/$system/${library#*:}"
    license="licenses/couch-host/$system/THIRD_PARTY_LICENSES.txt"
    [[ -s "$payload/$license" ]] || { echo "release payload is missing: $license" >&2; return 1; }
    python3 -I "$(dirname "${BASH_SOURCE[0]}")/lib/couch-host-library.py" "$system" "$payload/$library" || return 1
  done
}

verify_license_bundles() {
  local payload="$1" license
  [[ -s "$payload/frontend/licenses.txt" ]] || { echo "release payload is missing: frontend/licenses.txt" >&2; return 1; }
  local scenewire_files=(licenses/godot-scenewire-LICENSE licenses/godot-scenewire-NOTICE)
  verify_capture_binaries "$payload"
  verify_host_libraries "$payload"
  # Older releases verified by the Workshop uploader used one renderer repository.
  if [[ -e "$payload/${scenewire_files[0]}" || -e "$payload/${scenewire_files[1]}" ]] \
    || jq -e '.dependencies | has("godotScenewire")' "$payload/build-info.txt" >/dev/null; then
    for license in "${scenewire_files[@]}"; do
      [[ -s "$payload/$license" ]] || { echo "release payload is missing: $license" >&2; return 1; }
    done
    jq -e '.dependencies | [.spirectl, .godotScenewire, .godotSceneWeb] | all(type == "string" and test("^[a-f0-9]{40}$"))' \
      "$payload/build-info.txt" >/dev/null || { echo "payload build-info.txt is invalid" >&2; return 1; }
  fi
  # Every payload ships a client pack, so every build-info names the Couch Client commit that built it. That
  # repository uses SHA-256 object ids (64 digits); 40 stays accepted for a SHA-1 mirror.
  jq -e '.dependencies.godotCouchClient | type == "string" and test("^([a-f0-9]{40}|[a-f0-9]{64})$")' \
    "$payload/build-info.txt" >/dev/null || { echo "payload build-info.txt has no valid godotCouchClient commit" >&2; return 1; }
  verify_crate_license_bundle "$payload/licenses/msdf-generator" "MSDF generator"
  verify_crate_license_bundle "$payload/licenses/render-capture/net" "Render-stream net module"
}

# The signed pack itself, and build-info.txt's record of it.
verify_client_pack() {
  local payload="$1" summary
  if [[ -n "${COUCHCOOP_EXPECTED_PACK_FINGERPRINT:-}" ]]; then
    summary="$(python3 -I "$(dirname "${BASH_SOURCE[0]}")/verify-client-pack.py" "$payload/client-pack" \
      --expected-fingerprint "$COUCHCOOP_EXPECTED_PACK_FINGERPRINT")" || return 1
  else
    echo 'verify-release-archive: note: COUCHCOOP_EXPECTED_PACK_FINGERPRINT unset; the client pack signature is checked but its publisher key is not pinned' >&2
    summary="$(python3 -I "$(dirname "${BASH_SOURCE[0]}")/verify-client-pack.py" "$payload/client-pack")" || return 1
  fi
  jq -e --argjson pack "$summary" '
    .clientPack == ($pack | {packVersion, sha256, publisherId, fingerprint}) and .clientPack.packVersion == .version
  ' "$payload/build-info.txt" >/dev/null || {
    echo "payload build-info.txt clientPack does not describe the shipped client pack $summary" >&2
    return 1
  }
}

# The included copy of the touch mod, and build-info.txt's record of it. They come together or not at all:
# releases from before the touch mod have neither, and --require-touch-mod refuses those.
verify_touch_mod() {
  local payload="$1" list_file="$2" licence=licenses/sts2-better-touch-LICENSE
  local directory copy first=""
  if ! jq -e '.dependencies | has("betterTouch")' "$payload/build-info.txt" >/dev/null; then
    [[ "$require_touch_mod" == 0 ]] || {
      echo "payload build-info.txt has no betterTouch commit, and --require-touch-mod asks for the touch mod" >&2
      return 1
    }
    if grep -Eq '(^|/)CouchCoop\.BetterTouch\.dll$' "$list_file" || grep -Fxq "$licence" "$list_file"; then
      echo "release payload holds the touch mod, but build-info.txt records no betterTouch commit" >&2
      return 1
    fi
    return 0
  fi
  jq -e '.dependencies.betterTouch | type == "string" and test("\\A([a-f0-9]{40}|[a-f0-9]{64})\\z")' \
    "$payload/build-info.txt" >/dev/null || { echo "payload build-info.txt has no valid betterTouch commit" >&2; return 1; }
  [[ -f "$payload/$licence" && -s "$payload/$licence" ]] || { echo "release payload is missing: $licence" >&2; return 1; }
  while IFS= read -r directory; do
    copy="$payload/lanes/$directory/$RELEASE_TOUCH_ASSEMBLY"
    [[ -s "$copy" ]] || {
      echo "release payload lanes/$directory/ is missing: $RELEASE_TOUCH_ASSEMBLY" >&2
      return 1
    }
    if [[ -z "$first" ]]; then
      first="$copy"
    elif ! cmp -s "$first" "$copy"; then
      echo "release payload lanes hold different builds of $RELEASE_TOUCH_ASSEMBLY" >&2
      return 1
    fi
  done < <(payload_lane_directories "$list_file")
  # A development build of the touch mod reads switches named BETTERTOUCH_*. An assembly keeps the names of
  # members as UTF-8 and its texts as UTF-16, so both are looked for.
  python3 -I - "$first" <<'PYTOUCH' || { echo "release payload $RELEASE_TOUCH_ASSEMBLY holds development code" >&2; return 1; }
import sys
data = open(sys.argv[1], "rb").read()
sys.exit(any("BETTERTOUCH_".encode(encoding) in data for encoding in ("utf-8", "utf-16-le")))
PYTOUCH
}

verify_file_list() {
  local list_file="$1" path required directory lane lane_directories=()
  if LC_ALL=C sort "$list_file" | uniq -d | grep -q .; then
    echo "release payload contains duplicate paths" >&2
    return 1
  fi
  while IFS= read -r path; do
    is_normalized_path "$path" || { echo "release path is not normalized: $path" >&2; return 1; }
    verify_no_fmod_component "$path" || return 1
    # The mod looks for the touch mod beside CouchCoop.Mod.dll, and nowhere else.
    if [[ "${path##*/}" == "$RELEASE_TOUCH_ASSEMBLY" && ! "$path" =~ ^lanes/[^/]+/[^/]+$ ]]; then
      echo "release payload holds the touch mod outside lanes/<floor>/: $path" >&2
      return 1
    fi
    case "$path" in
      hot-reload|hot-reload/*)
        echo "release payload contains forbidden hot-reload path: $path" >&2
        return 1
        ;;
      Spirectl.Sts2.dll)
        echo "release payload contains the bridge's default-named shared runtime: $path" >&2
        return 1
        ;;
      CouchCoop.Mod.dll|CouchCoop.Spirectl.dll)
        # A lane assembly at the root is the failure this layout exists to prevent: it is one lane's
        # build sitting where the loader-neutral shared tree goes, and whichever lane wrote it last
        # would win for every player.
        echo "release payload holds a lane assembly at its root; it belongs in lanes/<floor>/: $path" >&2
        return 1
        ;;
      lanes/*)
        # Said here rather than left to the allowlist, so a directory named after a version nobody
        # reviewed reads as what it is instead of as an unexplained path rejection.
        directory="${path#lanes/}"
        directory="${directory%%/*}"
        release_lane_from_dir_name "$directory" >/dev/null || {
          echo "release payload holds lanes/$directory/, which is not a reviewed lane's game floor: $path" >&2
          return 1
        }
        ;;
    esac
    # STS2 reads EVERY name ending in .json as a mod manifest, and it RECURSES -- so depth is no escape,
    # and neither is a dot-directory: Godot's hidden-file test is platform-split, a dot prefix hides a
    # file on Linux but not on Windows, where a zip-extracted file carries no FILE_ATTRIBUTE_HIDDEN. Any
    # second .json anywhere under the payload loads as a manifest on every Windows player's machine and
    # fails with no id. This is why the build metadata ships as build-info.txt and the boot manifest ships
    # as the extensionless `app-boot`; do not "fix" either extension back. A shipped
    # frontend/.vite/manifest.json is exactly what a v0.2.3 player reported from the field.
    case "$path" in
      couchcoop.json) ;;
      *.json)
        echo "release payload holds a second .json, which STS2 scans as a mod manifest: $path" >&2
        return 1
        ;;
    esac
    is_allowed_payload_file "$path" || { echo "release path is not allowlisted: $path" >&2; return 1; }
    case "$path" in
      *.pdb|*.map|*.cs|*.ts|*.vue|*.props|*.targets|*.deps.json|*.runtimeconfig.json|sts2.dll|GodotSharp.dll|0Harmony.dll|CouchCoop.Sts2.ReferenceSdk.dll|MonoMod.Backports.dll|MonoMod.ILHelpers.dll|Sentry.dll|SmartFormat.dll|SmartFormat.ZString.dll|Steamworks.NET.dll)
        echo "release contains a forbidden source/debug/build-time file: $path" >&2
        return 1
        ;;
    esac
  done < "$list_file"
  verify_hosted_files "$list_file" || return 1
  if grep -q '^render-capture/macos/' "$list_file"; then
    for required in librender_stream_capture.dylib librender_stream_net.dylib render_stream_capture.gdextension; do
      grep -Fxq "render-capture/macos/$required" "$list_file" || {
        echo "release payload is missing: render-capture/macos/$required" >&2; return 1;
      }
    done
    # A payload with a macOS capture serves macOS, so it carries that host library too.
    for required in couch-host/macos/libcouch_host.dylib licenses/couch-host/macos/THIRD_PARTY_LICENSES.txt; do
      grep -Fxq "$required" "$list_file" || { echo "release payload is missing: $required" >&2; return 1; }
    done
  fi
  for required in "${required_files[@]}"; do
    grep -Fxq "$required" "$list_file" || { echo "release payload is missing: $required" >&2; return 1; }
  done
  grep -Eq '^render-capture/linux/calibration\.[^/]+$' "$list_file" || {
    echo "release payload is missing Linux capture calibration records" >&2
    return 1
  }
  grep -Eq '^licenses/npm/[^/]+\.LICENSE$' "$list_file" || {
    echo "release payload is missing npm license texts" >&2
    return 1
  }

  # At least one lane, every lane directory a reviewed lane's floor, and every lane complete. A lane
  # directory missing an assembly is worse than a missing lane: the selector would pick it and the
  # mod would fail at load with a file-not-found nobody can act on.
  lane_directories=()
  while IFS= read -r directory; do lane_directories+=("$directory"); done < <(payload_lane_directories "$list_file")
  [[ ${#lane_directories[@]} -gt 0 ]] || {
    echo "release payload carries no lanes/<floor>/ directory, so no game build can load it" >&2
    return 1
  }
  for directory in "${lane_directories[@]}"; do
    lane="$(release_lane_from_dir_name "$directory")" || {
      echo "release payload holds lanes/$directory/, which is not a reviewed lane's game floor" >&2
      return 1
    }
    for required in "${lane_assemblies[@]}"; do
      grep -Fxq "lanes/$directory/$required" "$list_file" || {
        echo "release payload lane $lane (lanes/$directory/) is missing: $required" >&2
        return 1
      }
    done
  done
}

verify_loader_has_no_hot_reload_symbols() {
  local loader="$1" symbol
  for symbol in \
    CouchCoopHotReloadProtocol \
    DescribeSpirectlHotReloadStatusJson \
    RequestSpirectlHotReloadJsonAsync; do
    if grep -aFq "$symbol" "$loader"; then
      echo "release loader contains forbidden hot-reload symbol: $symbol" >&2
      return 1
    fi
  done
}

# build-info.txt is the only thing in the payload that is not derivable from the payload: it records
# which reference package each lane was built against. The gate reads the lane SET out of it, holds
# it to the lane directories that actually ship, and holds the manifest to both.
#
# <build info> <manifest> <expected version|""> <payload lane>...
verify_build_info_and_manifest() {
  local build_info="$1" manifest="$2" expected_version="$3"
  shift 3
  local payload_lanes=("$@")
  local lane build_info_version manifest_version expected_min actual_min
  local declared=() expected_directory expected_floor

  jq -e '
    .schemaVersion == "couchcoop-release-build-info/v2"
    and (.version | type == "string" and length > 0)
    and (.dependencies.sts2References | type == "object")
    and (.dependencies.sts2References | length > 0)
    and (.dependencies.sts2References | to_entries | all(
      (.key | type == "string" and length > 0)
      and (.value.id | type == "string" and length > 0)
      and (.value.version | type == "string" and length > 0)
      and (.value.laneDirectory | type == "string" and length > 0)
      and (.value.minGameVersion | type == "string" and length > 0)))
  ' "$build_info" >/dev/null || { echo "payload build-info.txt is invalid" >&2; return 1; }

  # sts2References is keyed BY LANE now -- one merged payload is built from more than one reference
  # package, so a single {lane, id, version} object could only ever describe one of them.
  declared=()
  while IFS= read -r lane; do declared+=("$lane"); done < <(jq -r '.dependencies.sts2References | keys_unsorted[]' "$build_info" | LC_ALL=C sort)
  for lane in "${declared[@]}"; do
    release_lane_is_valid_name "$lane" || { echo "payload build-info.txt declares an unusable lane: $lane" >&2; return 1; }
    release_lane_is_known "$lane" || { echo "payload build-info.txt declares an unreviewed lane: $lane" >&2; return 1; }
    expected_directory="$(release_lane_dir_name "$lane")"
    expected_floor="$(release_lane_game_floor "$lane")"
    [[ "$(jq -r --arg lane "$lane" '.dependencies.sts2References[$lane].laneDirectory' "$build_info")" == "$expected_directory" ]] || {
      echo "payload build-info.txt puts lane $lane somewhere other than lanes/$expected_directory/" >&2
      return 1
    }
    [[ "$(jq -r --arg lane "$lane" '.dependencies.sts2References[$lane].minGameVersion' "$build_info")" == "$expected_floor" ]] || {
      echo "payload build-info.txt declares a floor for lane $lane that is not the reviewed $expected_floor" >&2
      return 1
    }
  done
  # The record and the payload must name the same lanes. A build-info that claims a lane the archive
  # does not carry is how a player on that branch gets told they have a build they do not have.
  diff <(printf '%s\n' "${declared[@]}") <(printf '%s\n' "${payload_lanes[@]}") >/dev/null || {
    echo "payload build-info.txt lanes [${declared[*]}] do not match the shipped lanes [${payload_lanes[*]}]" >&2
    return 1
  }

  build_info_version="$(jq -r '.version' "$build_info")"
  if [[ -n "$expected_version" && "$build_info_version" != "$expected_version" ]]; then
    echo "payload build-info.txt version is '$build_info_version', not the requested '$expected_version'" >&2
    return 1
  fi

  manifest_version="$(jq -r '.version // empty' "$manifest")"
  if [[ -n "$expected_version" && "$manifest_version" != "$expected_version" ]]; then
    echo "manifest version mismatch" >&2
    return 1
  fi
  [[ "$manifest_version" == "$build_info_version" ]] || {
    echo "manifest version '$manifest_version' disagrees with build-info.txt '$build_info_version'" >&2
    return 1
  }

  # The floor the MERGED payload declares: the lowest floor among the lanes it carries, recomputed
  # here rather than trusted from whoever stamped the manifest. Too high and the one payload refuses
  # to load on the older branch it also carries. Unparseable is worse still:
  # MOD_ERROR.GAME_VERSION_INVALID fails the mod on every game build, the right one included.
  expected_min="$(release_payload_min_game_version "${payload_lanes[@]}")"
  actual_min="$(jq -r '.min_game_version // empty' "$manifest")"
  if [[ -n "$actual_min" && ! "$actual_min" =~ ^v?[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "manifest min_game_version does not parse as [v]MAJOR.MINOR.PATCH: $actual_min" >&2
    return 1
  fi
  [[ "$actual_min" == "$expected_min" ]] || {
    echo "manifest min_game_version is '${actual_min:-unset}' but lanes [${payload_lanes[*]}] require '${expected_min:-unset}'" >&2
    return 1
  }
}

# The lanes a payload carries, as lane names, sorted. verify_file_list has already refused any
# directory that is not a reviewed lane's floor, so every lookup here resolves.
resolve_payload_lanes() {
  local list_file="$1" directory lane lanes=()
  while IFS= read -r directory; do
    lane="$(release_lane_from_dir_name "$directory")" || return 1
    lanes+=("$lane")
  done < <(payload_lane_directories "$list_file")
  payload_lanes=()
  while IFS= read -r lane; do payload_lanes+=("$lane"); done < <(printf '%s\n' ${lanes[@]+"${lanes[@]}"} | LC_ALL=C sort)
}

# What the CALLER said it expected, kept separate from what the payload happens to contain. A
# single-lane payload is a legitimate local build (COUCHCOOP_RELEASE_STS2_LANE); a single-lane
# RELEASE is a branch full of players who silently get nothing, so the release gate passes
# --complete and this is where the two part company.
verify_lane_expectations() {
  local lane missing=() known=()
  for lane in ${requested_lanes[@]+"${requested_lanes[@]}"}; do
    printf '%s\n' "${payload_lanes[@]}" | grep -Fxq "$lane" \
      || { echo "release payload does not carry the requested lane: $lane" >&2; return 1; }
  done
  [[ "$require_complete" == "1" ]] || return 0
  known=()
  while IFS= read -r lane; do known+=("$lane"); done < <(release_lane_known_names | LC_ALL=C sort)
  for lane in "${known[@]}"; do
    printf '%s\n' "${payload_lanes[@]}" | grep -Fxq "$lane" || missing+=("$lane")
  done
  [[ ${#missing[@]} -eq 0 ]] || {
    echo "release payload is not complete: no lane directory for [${missing[*]}]" >&2
    return 1
  }
}

# The published per-file manifest is gone; this recreates it from the archive on demand.
emit_contents_manifest() {
  local root="$1" destination="$2" lines="$3" relative
  : > "$lines"
  while IFS= read -r relative; do
    jq -cn --arg path "couchcoop/$relative" --arg sha256 "$(release_sha256 "$root/$relative")" \
      --argjson size "$(release_file_size "$root/$relative")" '{path: $path, size: $size, sha256: $sha256}' >> "$lines"
  done < <(release_list_files "$root")
  jq -s '{schemaVersion: "couchcoop-release-contents/v1", files: .}' "$lines" > "$destination"
}

payload=""
version=""
requested_lanes=()
require_complete=0
require_touch_mod=0
payload_lanes=()
archive=""
checksums=""
emit_contents=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --payload) payload="${2:-}"; shift 2 ;;
    --version) version="${2:-}"; shift 2 ;;
    --lane) requested_lanes+=("${2:-}"); shift 2 ;;
    --complete) require_complete=1; shift ;;
    --require-touch-mod) require_touch_mod=1; shift ;;
    --archive) archive="${2:-}"; shift 2 ;;
    --checksums) checksums="${2:-}"; shift 2 ;;
    --emit-contents) emit_contents="${2:-}"; shift 2 ;;
    *) usage; exit 2 ;;
  esac
done
for requested in ${requested_lanes[@]+"${requested_lanes[@]}"}; do
  release_lane_is_valid_name "$requested" || { echo "unusable lane name: $requested" >&2; exit 2; }
  release_lane_is_known "$requested" || { echo "unreviewed lane name: $requested" >&2; exit 2; }
done

tmp_dir="$(mktemp -d "${TMPDIR:-/tmp}/couchcoop-release-verify.XXXXXX")"
trap 'rm -rf "$tmp_dir"' EXIT
file_list="$tmp_dir/files.txt"

if [[ -n "$archive" ]]; then
  [[ -f "$archive" ]] || { echo "archive does not exist" >&2; exit 2; }
  archive_entries="$tmp_dir/archive-entries.txt"
  unzip -Z1 "$archive" > "$archive_entries"
  while IFS= read -r entry; do
    is_normalized_path "$entry" || { echo "archive path is not normalized: $entry" >&2; exit 1; }
    verify_no_fmod_component "$entry" || exit 1
    [[ "$entry" == couchcoop || "$entry" == couchcoop/* ]] || {
      echo "archive has an entry outside couchcoop/: $entry" >&2
      exit 1
    }
    case "$entry" in
      couchcoop/hot-reload|couchcoop/hot-reload/*)
        echo "archive contains forbidden hot-reload path: $entry" >&2
        exit 1
        ;;
    esac
  done < "$archive_entries"
  if LC_ALL=C sort "$archive_entries" | uniq -d | grep -q .; then
    echo "archive contains duplicate entries" >&2
    exit 1
  fi
  sed -n '/^couchcoop\/.*[^\/]$/s#^couchcoop/##p' "$archive_entries" > "$file_list"
  verify_file_list "$file_list"
  resolve_payload_lanes "$file_list"
  verify_lane_expectations

  # Every entry is extracted once, which is also the CRC check, and the rest of the gate then reads
  # real files instead of piping each one back out of the zip.
  extract_root="$tmp_dir/extract"
  mkdir -p "$extract_root"
  unzip -qq -o "$archive" -d "$extract_root" || {
    echo "archive did not extract cleanly (CRC or format error): $archive" >&2
    exit 1
  }
  payload_root="$extract_root/couchcoop"
  verify_touch_mod "$payload_root" "$file_list"
  verify_license_bundles "$payload_root"
  verify_client_pack "$payload_root"
  verify_loader_has_no_hot_reload_symbols "$payload_root/couchcoop.dll"
  verify_build_info_and_manifest \
    "$payload_root/build-info.txt" "$payload_root/couchcoop.json" "$version" "${payload_lanes[@]}"
  if [[ -n "$emit_contents" ]]; then
    emit_contents_manifest "$payload_root" "$emit_contents" "$tmp_dir/contents.ndjson"
  fi

  if [[ -n "$checksums" ]]; then
    [[ -f "$checksums" ]] || { echo "checksum file does not exist" >&2; exit 2; }
    # --ignore-missing checks what is here and still fails when nothing was verified, so a checksum
    # file that does not name this archive is caught. It mattered more when one SHA256SUMS covered
    # several per-lane archives; kept because a caller may hold the file without every asset beside
    # it, and a checksum file naming nothing it can see must still fail.
    release_verify_checksums "$checksums"
  fi
  echo "verify-release-archive: archive ok (lanes: ${payload_lanes[*]})"
  exit 0
fi

[[ -n "$payload" && -n "$version" && ${#requested_lanes[@]} -gt 0 && -d "$payload" ]] || { usage; exit 2; }
if find "$payload" -type l -print -quit | grep -q .; then
  echo "release payload contains a symlink" >&2
  exit 1
fi
while IFS= read -r relative_directory; do
  verify_no_fmod_component "$relative_directory" || exit 1
  case "$relative_directory" in
    hot-reload|hot-reload/*)
      echo "release payload contains forbidden hot-reload directory: $relative_directory" >&2
      exit 1
      ;;
  esac
done < <(release_list_directories "$payload")
release_list_files "$payload" > "$file_list"
verify_file_list "$file_list"
resolve_payload_lanes "$file_list"
verify_lane_expectations
verify_touch_mod "$payload" "$file_list"
verify_license_bundles "$payload"
verify_client_pack "$payload"
verify_loader_has_no_hot_reload_symbols "$payload/couchcoop.dll"
verify_build_info_and_manifest \
  "$payload/build-info.txt" "$payload/couchcoop.json" "$version" "${payload_lanes[@]}"
echo "verify-release-archive: payload ok (lanes: ${payload_lanes[*]})"
