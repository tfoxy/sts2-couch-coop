#!/usr/bin/env bash
set -euo pipefail
[ -n "${RIG_EXEC_HELD:-}${STS2_HEAVY_REENTRY:-}" ] || STS2_HEAVY_REENTRY=1 exec "$(dirname "${BASH_SOURCE[0]}")/heavy.sh" build-local-mod -- bash "$0" "$@"
unset STS2_HEAVY_REENTRY

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/renderer-source-roots.sh
source "$repo_root/scripts/lib/renderer-source-roots.sh"
# shellcheck source=lib/client-pack.sh
source "$repo_root/scripts/lib/client-pack.sh"
config_path="${CouchCoopLocalConfigPath:-$repo_root/sts2.local.yaml}"
configuration="${COUCHCOOP_CONFIGURATION:-Debug}"
# `sts2 game deploy --build` exports the absolute directory it will copy into the mods folder.
# Honour it so the build and the deploy can never disagree about where the mod was written; an
# explicit --output (which sts2 also passes, via the `{deployOutputDir}` token) still wins.
output_dir="${SPIRECTL_DEPLOY_OUTPUT_DIR:-${COUCHCOOP_LOCAL_MOD_DIR:-}}"

usage() {
  cat >&2 <<'EOF'
usage: scripts/build-local-mod.sh [--output <dir>] [--configuration Debug|Release]

By default, builds into game.modsDir/couchcoop or game.path/mods/couchcoop, resolved via
`sts2 --json config resolve` (falling back to reading sts2.local.yaml directly).
Honours $SPIRECTL_DEPLOY_OUTPUT_DIR (set by `sts2 game deploy --build`) when no --output is given.
Builds the hosted web client from COUCHCOOP_COUCH_CLIENT_ROOT (default ../godot-couch-client) into frontend/
and the old browser page into frontend-legacy/. Prepare the client checkout as described in its docs/hosted-web.md.
Builds the shared host library when its sources in the Couch Client checkout changed, into couch-host/<system>/,
and that checkout's host dialog pack into couch-host/couch_host_ui.pck.
Builds the new renderer's parts when stale (scripts/build-render-stream.sh); COUCHCOOP_SKIP_RENDER_STREAM=1 skips.
Builds the native client pack with client-pack/build.sh and stages it in client-pack/ beside frontend/, as a
release does. It always signs with the private companion's development key as the development publisher, never
with COUCH_PACK_SIGNING_KEY. Without the companion, the official non-mono Godot 4.8 editor (COUCH_PACK_GODOT or
mise) or the pack signing tool it skips the pack with a note;
COUCHCOOP_REQUIRE_CLIENT_PACK=1 makes that an error.
EOF
}

yaml_value() {
  local key="$1"
  [[ -f "$config_path" ]] || return 0
  sed -nE "s/^[[:space:]]*${key}[[:space:]]*:[[:space:]]*\"([^\"]*)\"[[:space:]]*(#.*)?$/\1/p;
           s/^[[:space:]]*${key}[[:space:]]*:[[:space:]]*'([^']*)'[[:space:]]*(#.*)?$/\1/p;
           s/^[[:space:]]*${key}[[:space:]]*:[[:space:]]*([^#[:space:]][^#]*)[[:space:]]*(#.*)?$/\1/p" "$config_path" | head -n 1 | sed -E 's/[[:space:]]+$//'
}

# One resolve call, cached: `sts2 --json config resolve` is the single source of truth for the
# game paths (it merges sts2.config.yaml, sts2.local.yaml and sts2's own defaults, and returns
# absolute values). The sed reader above stays as the fallback so building the mod never REQUIRES
# the CLI to be installed -- the shipped mod must not depend on it.
resolved_config=""
resolved_config_loaded=""
load_resolved_config() {
  [[ -n "$resolved_config_loaded" ]] && return 0
  resolved_config_loaded=1
  command -v sts2 >/dev/null 2>&1 || return 0
  command -v jq >/dev/null 2>&1 || return 0
  resolved_config="$( (cd "$repo_root" && sts2 --json config resolve modsDir gamePath assembliesDir) 2>/dev/null || true)"
}

# config_value <resolved-key> <sts2.local.yaml-key>
config_value() {
  load_resolved_config
  local value=""
  if [[ -n "$resolved_config" ]]; then
    value="$(printf '%s' "$resolved_config" | jq -r --arg key "$1" '.[$key] // empty' 2>/dev/null || true)"
  fi
  if [[ -z "$value" ]]; then
    value="$(yaml_value "$2" || true)"
  fi
  printf '%s' "$value"
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --output)
      output_dir="${2:-}"
      shift 2
      ;;
    --configuration)
      configuration="${2:-}"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      usage
      exit 2
      ;;
  esac
done

command -v jq >/dev/null 2>&1 || {
  echo "build-local-mod: jq is required for the version guard and deployed mod stamp." >&2
  exit 1
}

# Load in the parent shell so config_value's command substitutions share the cached result.
load_resolved_config
msbuild_args=()
resolved_config_dir="$(printf '%s' "$resolved_config" | jq -r '.configDir // empty' 2>/dev/null || true)"
if [[ -n "$resolved_config_dir" && "$resolved_config_dir" != "$repo_root" &&
      -f "$resolved_config_dir/sts2.local.yaml" ]]; then
  config_path="$resolved_config_dir/sts2.local.yaml"
  msbuild_args+=("-p:CouchCoopLocalConfigPath=$config_path")
fi

if [[ ! -f "$config_path" ]]; then
  echo "Missing sts2.local.yaml; create it with game.path and game.assembliesDir." >&2
  exit 1
fi

assemblies_dir="${STS2_ASSEMBLIES_DIR:-$(config_value assembliesDir assembliesDir)}"
if [[ -z "$assemblies_dir" ]]; then
  echo "Missing game.assembliesDir in $config_path; set it or STS2_ASSEMBLIES_DIR before building." >&2
  exit 1
fi
case "$assemblies_dir" in
  /*) ;;
  *) assemblies_dir="$repo_root/$assemblies_dir" ;;
esac
msbuild_args+=("-p:Sts2AssembliesDir=$assemblies_dir")

game_path="$(config_value gamePath path)"
explicit_output="$output_dir"
if [[ -z "$output_dir" ]]; then
  mods_dir="$(config_value modsDir modsDir)"
  if [[ -z "$mods_dir" ]]; then
    if [[ -z "$game_path" ]]; then
      echo "Missing game.path in sts2.local.yaml; cannot choose a default mods output directory." >&2
      exit 1
    fi
    mods_dir="$game_path/mods"
  fi
  output_dir="$mods_dir/couchcoop"
fi

case "$output_dir" in
  /*) ;;
  *) output_dir="$repo_root/$output_dir" ;;
esac

# An explicit deploy destination can name a different install than the CLI's current config.
if [[ -n "$explicit_output" ]]; then
  output_game_path="$(dirname "$(dirname "$output_dir")")"
  if [[ -f "$output_game_path/release_info.json" ]]; then
    game_path="$output_game_path"
  fi
fi
if [[ -n "$game_path" && "$game_path" != /* ]]; then
  game_path="$repo_root/$game_path"
fi

release_version() {
  [[ -f "$1" ]] || return 0
  jq -r '.version | select(type == "string" and length > 0)' "$1" 2>/dev/null || true
}

compiled_release_info="$assemblies_dir/../release_info.json"
target_release_info="${game_path:-<unresolved gamePath>}/release_info.json"
compiled_version="$(release_version "$compiled_release_info")"
target_version="$(release_version "$target_release_info")"
if [[ -n "$compiled_version" && -n "$target_version" ]]; then
  if [[ "$compiled_version" != "$target_version" ]]; then
    printf 'Refusing local build: compiled game %s (%s) differs from target game %s (%s).\n' \
      "$compiled_version" "$assemblies_dir" "$target_version" "$game_path" >&2
    echo 'Use scripts/with-game-branch.sh <branch> -- scripts/build-local-mod.sh; scripts/with-game-branch.sh list shows branches.' >&2
    exit 3
  fi
else
  skip_reasons=()
  [[ -n "$compiled_version" ]] || skip_reasons+=("compiled version unavailable at $compiled_release_info;")
  [[ -n "$target_version" ]] || skip_reasons+=("target version unavailable at $target_release_info;")
  printf 'Local build version guard skipped: %s\n' "${skip_reasons[*]}" >&2
fi

# Decided before anything is written, so a required pack that cannot be built fails fast.
client_pack_skip=""
couch_client_root="$(couchcoop_couch_client_root "$repo_root")"
if [[ ! -x "$couch_client_root/scripts/build-hosted-web.sh" ]]; then
  echo "build-local-mod: need a Couch Client checkout with scripts/build-hosted-web.sh at $couch_client_root (set COUCHCOOP_COUCH_CLIENT_ROOT)" >&2
  exit 1
fi
# shellcheck source=lib/client-pack-godot.sh
source "$repo_root/scripts/lib/client-pack-godot.sh"
client_pack_godot="$(couch_pack_godot)"
# client-pack/build.sh refuses any other editor, so the same test here keeps that failure out of a half-written deploy.
if [[ ! -f "$couch_client_root/tools/sign-pack.py" ]]; then
  client_pack_skip="no pack signing tool at $couch_client_root/tools/sign-pack.py"
elif ! couch_pack_godot_matches "$client_pack_godot"; then
  client_pack_skip="no Godot $COUCH_PACK_GODOT_VERSION editor (official non-mono; install it with mise or set COUCH_PACK_GODOT)"
elif [[ ! -d "$repo_root/private" ]]; then
  # The development key lives in the companion; a local deploy never signs with any other key.
  client_pack_skip='no development key (the private companion at private/ holds it)'
fi
if [[ -n "$client_pack_skip" && "${COUCHCOOP_REQUIRE_CLIENT_PACK:-}" == 1 ]]; then
  echo "build-local-mod: COUCHCOOP_REQUIRE_CLIENT_PACK=1 but the client pack cannot be built: $client_pack_skip" >&2
  exit 1
fi

# The shared host library (addresses, discovery replies), rebuilt only when its sources changed. Before the install
# is touched, so a failed build leaves it as it was.
couch_host_target=""
case "$(uname -sm)" in
  'Linux x86_64') couch_host_target=linux ;;
  Darwin*) couch_host_target=macos ;;
esac
couch_host_build=""
if [[ -z "$couch_host_target" ]]; then
  echo "build-local-mod: skipping the host library: no build for $(uname -sm); the mod uses its own code" >&2
elif [[ ! -f "$couch_client_root/host/scripts/build.sh" ]]; then
  echo "build-local-mod: skipping the host library: no host/ at $couch_client_root; the mod uses its own code" >&2
else
  couch_host_build="$repo_root/.sts2/couch-host/$couch_host_target"
  COUCHCOOP_COUCH_CLIENT_ROOT="$couch_client_root" \
    "$repo_root/scripts/build-couch-host.sh" --target "$couch_host_target" --out "$couch_host_build" >&2
fi

# The shared host dialog (unless COUCHCOOP_HOST_DIALOG=old): one resource pack for every system.
couch_dialog_pack=""
if [[ -f "$couch_client_root/host/scripts/build-ui.py" ]] && command -v python3 >/dev/null; then
  couch_dialog_pack="$repo_root/.sts2/couch-host/couch_host_ui.pck"
  python3 -I "$couch_client_root/host/scripts/build-ui.py" --out "$couch_dialog_pack" >&2
else
  echo "build-local-mod: skipping the host dialog pack: it needs python3 and $couch_client_root/host/scripts/build-ui.py" >&2
fi

# Finish compilation (including the predictor) before touching an existing install.
mkdir -p "$repo_root/.local"
staging="$(mktemp -d "$repo_root/.local/publish.XXXXXXXX")"
trap 'rm -rf "$staging"' EXIT
dotnet publish "$repo_root/src/CouchCoop.Mod.Loader/CouchCoop.Mod.Loader.csproj" \
  -c "$configuration" \
  "${msbuild_args[@]}" \
  -p:CouchCoopBuildToLocalMods=false \
  -p:CouchCoopEnableHotReload=true \
  -o "$staging"

dotnet build "$repo_root/src/CouchCoop.Mod.HotReload/CouchCoop.Mod.HotReload.csproj" \
  -c "$configuration" \
  "${msbuild_args[@]}" \
  -p:CouchCoopEnableHotReload=true \
  -p:HotReloadDeployDir="$staging/hot-reload"

mkdir -p "$output_dir"

"$repo_root/scripts/build-msdf-generator.sh"
# "Use new renderer (Beta)": the client core, the streaming seat's capture and its net module, each rebuilt only
# when stale, and render-capture/ deployed beside the assemblies (where StreamingSeatLaunch finds it, as in a
# release). Before the frontend build, which emits the core into frontend-legacy/app/render-stream/. Its summary goes to
# stderr: this script's own last stdout line is the JSON `sts2 game deploy` reads.
# COUCHCOOP_SKIP_RENDER_STREAM=1 skips it.
"$repo_root/scripts/build-render-stream.sh" --payload "$output_dir" >&2
if [[ "${COUCHCOOP_STREAM_AUDIO:-}" == gsw && "${COUCHCOOP_SKIP_RENDER_STREAM:-}" != 1 ]]; then
  "$repo_root/scripts/build-render-capture.sh" --fmod-only >&2
  cp "$repo_root/.sts2/render-capture/linux/libgrc_fmod.so" "$output_dir/render-capture/linux/"
fi
# Stage both pages before replacing either. On upgrade frontend/ still holds the old page,
# which the hosted client builder deliberately refuses to overwrite.
COUCHCLIENT_SCENEWIRE_ROOT="$(couchcoop_scenewire_root "$repo_root")" \
  "$couch_client_root/scripts/build-hosted-web.sh" "$staging/frontend" >&2
COUCHCOOP_FRONTEND_OUT_DIR="$staging/frontend-legacy" npm --prefix "$repo_root/frontend" run build
[[ -s "$staging/frontend/index.html" && -s "$staging/frontend-legacy/index.html" && -s "$staging/frontend-legacy/app-boot" ]] || {
  echo 'build-local-mod: incomplete browser page build' >&2
  exit 1
}

# Remove stale top-level managed assemblies from a previous deploy before publishing. `dotnet publish`
# overwrites but never deletes pre-existing files, so a renamed-away assembly (e.g. the old
# Spirectl.Sts2.dll, now shipped as CouchCoop.Spirectl.dll) would otherwise linger in the mod dir and
# could be picked up at load time. Subdirectories are handled separately.
#
# couchcoop.json and build-info.txt are swept for a DIFFERENT reason, and it cost a whole beta QA
# session. The loader project copies the manifest with CopyToOutputDirectory/CopyToPublishDirectory =
# PreserveNewest (CouchCoop.Mod.Loader.csproj:36), which compares timestamps and SKIPS the copy when
# the destination is newer — so a manifest left behind by an older release-archive install is never
# replaced. It kept declaring that archive's version, the game's beta build resolves a
# Workshop-plus-local duplicate by taking the HIGHER version, and every headless seat therefore loaded
# the published Workshop copy of the mod while the host ran this one. build-info.txt is stale in the
# same way and for the same reason. Deleting both forces PreserveNewest to re-copy, and
# scripts/stamp-local-mod.sh then writes the dev identity into the fresh files below.
find "$output_dir" -maxdepth 1 -type f \
  \( -name '*.dll' -o -name '*.pdb' -o -name 'couchcoop.json' -o -name 'build-info.txt' \) -delete

# And the same hazard one directory down, which is NOT covered by the -maxdepth 1 sweep above. A
# RELEASE payload carries the two lane-varying assemblies under lanes/<floor version>/ and the loader
# probes the chosen lane BEFORE the mod root — so a lanes/ tree left behind by a release-archive or
# Workshop install silently wins over the flat assemblies this script is about to write, and the dev
# build you just compiled never runs. A dev deploy is always single-lane and flat, so this directory
# is never ours to keep. The loader also logs the copy it ignored, but by then the wrong build is
# already loaded.
rm -rf "$output_dir/lanes" "$output_dir/frontend" "$output_dir/frontend-legacy"

cp -R "$staging/." "$output_dir/"

# couch-host/<system>/ below the mod root, where HostUi/HostLibrary.cs loads it, with the dialog's pack beside the
# system folders. An earlier deploy's files are removed first, so a skipped build never leaves a stale one in use.
rm -rf "$output_dir/couch-host"
if [[ -n "$couch_host_build" ]]; then
  mkdir -p "$output_dir/couch-host/$couch_host_target"
  for file in "$couch_host_build"/*couch_host.so "$couch_host_build"/*couch_host.dylib \
    "$couch_host_build/THIRD_PARTY_LICENSES.txt"; do
    [[ ! -f "$file" ]] || cp "$file" "$output_dir/couch-host/$couch_host_target/"
  done
fi
if [[ -n "$couch_dialog_pack" ]]; then
  mkdir -p "$output_dir/couch-host"
  cp "$couch_dialog_pack" "$output_dir/couch-host/"
fi

# Drop stray JSON a previous deploy left in hot-reload/. `dotnet build` overwrites but never deletes, so a
# .deps.json / .runtimeconfig.json from before those were disabled would linger — and STS2's ModManager
# scans every non-dot-dir *.json under the mod as a manifest and logs an [ERROR] for each one missing 'id'.
rm -f "$output_dir/hot-reload/CouchCoop.Mod.HotReload.deps.json" \
      "$output_dir/hot-reload/CouchCoop.Mod.HotReload.runtimeconfig.json"

# The native client pack, staged exactly as a release stages it, so this host serves it at /client-pack/.
# It is signed with the development key as the development publisher whatever the caller exported: the app pins
# the release publisher to the release key, and a local build of unreleased code must never carry either. A pack
# from an earlier deploy is removed first, so a skipped build never leaves a stale pack being served.
rm -rf "$output_dir/client-pack"
if [[ -n "$client_pack_skip" ]]; then
  echo "build-local-mod: skipping the client pack: $client_pack_skip" >&2
else
  env -u COUCH_PACK_SIGNING_KEY -u COUCH_PACK_VERSION COUCH_PACK_DEV_PUBLISHER=1 \
    COUCHCOOP_COUCH_CLIENT_ROOT="$couch_client_root" COUCH_PACK_GODOT="$client_pack_godot" \
    "$repo_root/client-pack/build.sh" >&2
  couchcoop_install_client_pack "$repo_root/client-pack/build/client-pack" "$output_dir"
fi

# Last, because it stamps what was actually published: a dev manifest version that cannot lose the
# game's Workshop-vs-local version comparison, plus the build-info.txt that says which source commit,
# API lane and sibling checkouts this deploy came from.
STS2_ASSEMBLIES_DIR="$assemblies_dir" CouchCoopLocalConfigPath="$config_path" \
  "$repo_root/scripts/stamp-local-mod.sh" --output "$output_dir" --configuration "$configuration"

printf '{"outputDir":"%s","configuration":"%s"}\n' "$output_dir" "$configuration"
