#!/usr/bin/env bash
# The source stamp of a staged render-stream capture (scripts/build-render-capture.sh): one sha256 over every
# input that changes the staged files, so scripts/build-render-stream.sh can skip a build whose stamp still
# matches. Sourced, not run.
#
# Inputs, in order:
#   - the target platform and development-path mode;
#   - the git tree ids at HEAD of Scenewire's capture sources (capture/, with the third_party/basis_universal/
#     and third_party/astcenc/ it compiles in), the net module (rs-net/, its vendored wtransport included) and
#     build-rs-net.sh;
#   - a hash of their uncommitted state (`git diff HEAD --binary`, then every untracked, unignored file), so a
#     dirty GSW checkout is stamped by its content rather than by HEAD alone;
#   - this repo's build-render-capture.sh and the calibration records it stages.
# Ignored output (capture/build/, rs-net/target/) is outside git's view and so outside the stamp.

render_capture_gsw_paths=(
  render-stream/capture
  render-stream/third_party/basis_universal
  render-stream/rs-net
  render-stream/scripts/build-rs-net.sh
)

# The vendored ASTC encoder, and the Godot ABI tables the capture can derive a calibration from when no
# record matches the executable (render_capture_stage_abi_tables). Optional: an older Scenewire checkout
# may lack either, and the stamp then records the path as absent instead of failing.
render_capture_gsw_optional_paths=(
  render-stream/third_party/astcenc
  render-stream/calibration/abi
)

# render_capture_stamp <gsw_root> <couch_repo_root> <calibration_file> [target] [dev_paths]
# prints `render-capture-stamp/1 <sha256>`,
# or fails when the GSW checkout's git state cannot be read (the caller then rebuilds).
render_capture_stamp() {
  local digest
  digest="$(set -o pipefail; render_capture_stamp_inputs "$@" | sha256sum)" || return 1
  printf 'render-capture-stamp/1 %s\n' "${digest%% *}"
}

# The stamp's input lines (see the header), for render_capture_stamp and for a reader asking why it changed.
render_capture_stamp_inputs() {
  local gsw_root="$1" repo_root="$2" calibration="$3" target="${4:-linux}" dev_paths="${5:-ON}"
  local path id untracked diff_hash
  local paths=("${render_capture_gsw_paths[@]}")
  if [[ "$target" == windows ]]; then
    paths+=(render-stream/scripts/lib/llvm-mingw.sh render-stream/scripts/w-imports.py)
  fi
  printf 'target %s\ndev-paths %s\n' "$target" "$dev_paths"
  for path in "${paths[@]}"; do
    id="$(git -C "$gsw_root" rev-parse "HEAD:$path")" || return 1
    printf '%s %s\n' "$id" "$path"
  done
  for path in "${render_capture_gsw_optional_paths[@]}"; do
    if id="$(git -C "$gsw_root" rev-parse -q --verify "HEAD:$path" 2>/dev/null)"; then
      printf '%s %s\n' "$id" "$path"
    else
      printf 'absent %s\n' "$path"
    fi
    paths+=("$path")
  done
  diff_hash="$(set -o pipefail; git -C "$gsw_root" diff HEAD --binary -- "${paths[@]}" | sha256sum)" || return 1
  printf 'diff %s\n' "${diff_hash%% *}"
  while IFS= read -r -d '' untracked; do
    printf 'untracked %s %s\n' "$(sha256sum < "$gsw_root/$untracked" | cut -d' ' -f1)" "$untracked"
  done < <(git -C "$gsw_root" ls-files -z --others --exclude-standard -- "${paths[@]}")
  printf 'script %s\n' "$(sha256sum < "$repo_root/scripts/build-render-capture.sh" | cut -d' ' -f1)"
  if [[ "$target" == windows ]]; then
    for path in "$repo_root"/eng/render-capture/windows/*.json; do
      [[ -f "$path" ]] || continue
      printf 'record %s %s\n' "$(basename "$path")" "$(sha256sum < "$path" | cut -d' ' -f1)"
    done
  else
    printf 'staging %s\n' "$(sha256sum < "$repo_root/scripts/lib/render-capture-stamp.sh" | cut -d' ' -f1)"
    for path in "$repo_root"/eng/render-capture/linux/*.json; do
      [[ -f "$path" ]] || continue
      printf 'record %s %s\n' "$(basename "$path")" "$(sha256sum < "$path" | cut -d' ' -f1)"
    done
    if [[ -n "$calibration" ]]; then
      [[ -s "$calibration" ]] || return 1
      printf 'calibration %s\n' "$(sha256sum < "$calibration" | cut -d' ' -f1)"
    fi
  fi
}

# Optional extra Linux record for development; committed candidates are always staged as well.
render_capture_calibration_source() {
  printf '%s\n' "${COUCHCOOP_RENDER_CAPTURE_CALIBRATION_SOURCE:-}"
}

# STS2 treats *.json as manifests, so candidates have extensionless engine IDs.
render_capture_stage_linux_records() {
  local repo_root="$1" out="$2" calibration="$3" record count=0
  if [[ -n "$calibration" && ! -s "$calibration" ]]; then
    echo "capture calibration source is missing: $calibration" >&2; return 1
  fi
  rm -f "$out/calibration" "$out"/calibration.*
  for record in "$repo_root"/eng/render-capture/linux/*.json; do
    [[ -f "$record" && "$record" != *.source.json ]] || continue
    cp "$record" "$out/calibration.$(basename "$record" .json)"
    count=$((count + 1))
  done
  [[ "$count" -gt 0 ]] || { echo 'no committed Linux capture records' >&2; return 1; }
  if [[ -n "$calibration" ]]; then cp "$calibration" "$out/calibration.0-operator"; fi
}

# Godot ABI tables, staged extensionless like the records (STS2 scans every *.json as a manifest). The
# seat uses the rendering-server table when no record matches the host executable, and the audio-driver
# table for audio-granted seats. With no rendering table, an unknown executable stays unsupported.
render_capture_stage_abi_tables() {
  local gsw_root="$1" out="$2" table
  rm -f "$out"/abi-table.*
  for table in "$gsw_root"/render-stream/calibration/abi/*.json; do
    [[ -f "$table" ]] || continue
    cp "$table" "$out/abi-table.$(basename "$table" .json)"
  done
}
