#!/usr/bin/env bash
# Check committed engine records against their identities and calibrator inputs before release builds.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/renderer-source-roots.sh
source "$repo_root/scripts/lib/renderer-source-roots.sh"
gsw_root="$(couchcoop_scenewire_root "$repo_root")"
calibrator="$gsw_root/render-stream/capture/tools/calibrate.py"
header= exes=()
while [[ $# -gt 0 ]]; do
  [[ $# -ge 2 ]] || { echo 'usage: check-render-capture-records.sh [--exe ENGINE_ID=PATH]... [--header H]' >&2; exit 2; }
  case "$1" in
    --exe) exes+=("$2") ;;
    --header) header="$2" ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift 2
done
if [[ ${#exes[@]} -gt 0 && ! -f "$header" ]]; then
  echo '--header is required with --exe for the calibrator verification' >&2; exit 2
fi
python3 -I - "$repo_root" "$calibrator" "${exes[@]}" <<'PY'
import hashlib, json, re, sys
from pathlib import Path
root, calibrator = map(Path, sys.argv[1:3])
def require(ok, message):
    if not ok: raise ValueError(message)
def sha(path): return hashlib.sha256(path.read_bytes()).hexdigest()
try:
    match = re.search(r'^CALIBRATOR_VERSION\s*=\s*[\'"]([^\'"]+)', calibrator.read_text(), re.M)
    require(match is not None, 'cannot read GSW calibrator version')
    version = match.group(1)
    records = {}
    for os, label in (('linux', 'Linux'), ('windows', 'Windows'), ('macos', 'macOS')):
        directory = root / 'eng/render-capture' / os
        identities = set()
        for path in sorted(directory.glob('*.source.json')):
            require(path.with_name(path.name.replace('.source.json', '.json')).is_file(), f'{label} orphan source record')
        for path in sorted(directory.glob('*.json')):
            if path.name.endswith('.source.json'): continue
            engine_id = path.stem
            prefix = f'{label} {engine_id}'
            record = json.loads(path.read_text())
            source = json.loads(path.with_suffix('.source.json').read_text())
            require(source['schema'] == 'couchcoop-render-capture-record-source/2', f'{prefix}: source schema')
            require(source['engineId'] == engine_id, f'{prefix}: source engineId')
            name = re.fullmatch(r'megadot-(\d+\.\d+\.\d+)-m(\d+)-([0-9a-f]{8})', engine_id)
            require(name is not None, f'{prefix}: invalid engineId name')
            require(sha(path) == source['recordSha256'], f'{prefix}: record sha256')
            engine = record['engine']
            require(engine['file_sha256' if os == 'macos' else 'sha256'] == source['exeSha256'], f'{prefix}: exe sha256')
            platforms = ('macos-arm64', 'macos-x86_64') if os == 'macos' else (f'{os}-x86_64',)
            require(engine['platform'] == source['platform'] and engine['platform'] in platforms, f'{prefix}: platform')
            if os == 'linux':
                build_id = engine['build_id']
                require(isinstance(build_id, str) and re.fullmatch(r'[0-9a-f]{8,}', build_id) is not None
                        and len(build_id) % 2 == 0, f'{prefix}: invalid GNU build-id')
                require(source['elfIdentity']['build_id'] == build_id, f'{prefix}: GNU build-id')
                require(record['calibrator']['header_sha256'] == source['calibrator']['headerSha256'],
                        f'{prefix}: calibrator header sha256')
                identity, id8 = build_id, build_id[:8]
            elif os == 'macos':
                for key in ('uuid', 'cputype', 'cpusubtype', 'slice_offset', 'slice_size', 'sha256', 'file_sha256'):
                    require(source['machoIdentity'][key] == engine[key], f'{prefix}: Mach-O {key}')
                uuid = engine['uuid']
                require(isinstance(uuid, str) and re.fullmatch(r'[0-9a-f]{32}', uuid) is not None,
                        f'{prefix}: invalid Mach-O UUID')
                arm64 = engine['platform'] == 'macos-arm64'
                require(engine['cputype'] == (0x100000c if arm64 else 0x1000007), f'{prefix}: Mach-O cputype')
                require(isinstance(engine['cpusubtype'], int) and
                        engine['cpusubtype'] & 0xffffff == (0 if arm64 else 3), f'{prefix}: Mach-O cpusubtype')
                for key in ('sha256', 'file_sha256'):
                    require(isinstance(engine[key], str) and re.fullmatch(r'[0-9a-f]{64}', engine[key]) is not None,
                            f'{prefix}: invalid Mach-O {key}')
                require(isinstance(engine['slice_offset'], int) and engine['slice_offset'] >= 0
                        and isinstance(engine['slice_size'], int) and engine['slice_size'] > 0,
                        f'{prefix}: invalid Mach-O slice range')
                require(record['calibrator']['header_sha256'] == source['calibrator']['headerSha256'],
                        f'{prefix}: calibrator header sha256')
                identity, id8 = (engine['cputype'], uuid), uuid[:8]
            else:
                for key in ('size_of_image', 'time_date_stamp', 'codeview_id', 'image_sha256'):
                    require(source['peIdentity'][key] == engine[key], f'{prefix}: PE {key}')
                codeview_id = engine['codeview_id']
                require(isinstance(codeview_id, str) and re.fullmatch(r'[0-9a-f]{32}:\d+', codeview_id) is not None,
                        f'{prefix}: invalid PE codeview_id')
                identity = tuple(engine[key] for key in ('size_of_image', 'time_date_stamp', 'codeview_id'))
                id8 = codeview_id[:8]
                if 'canvas_texture_storage' in record:
                    storage = record['canvas_texture_storage']
                    fields = {'global'} | {f'{backend}_{field}' for backend in ('rd', 'gles3')
                        for field in ('vptr', 'owner', 'stride', 'validator', 'diffuse', 'normal', 'specular', 'filter', 'repeat')}
                    require(isinstance(storage, dict) and set(storage) == fields | {'version'},
                            f'{prefix}: CanvasTexture storage fields')
                    require(type(storage['version']) is int and storage['version'] == 1,
                            f'{prefix}: CanvasTexture storage version')
                    for key in fields:
                        require(type(storage[key]) is int and storage[key] >= 0,
                                f'{prefix}: CanvasTexture {key} must be a non-negative integer')
                    image_base = int(engine['image_base'], 0)
                    for key in ('global', 'rd_vptr', 'gles3_vptr'):
                        require(storage[key] % 8 == 0 and image_base <= storage[key] < image_base + engine['size_of_image'],
                                f'{prefix}: CanvasTexture {key} must be 8-aligned and inside the image')
            require(name.group(3) == id8, f'{prefix}: engineId id8')
            require(identity not in identities, f'{prefix}: duplicate engine identity')
            identities.add(identity)
            engine_version = re.match(r'^MegaDot v(\d+\.\d+\.\d+)\.m\.(\d+)(?:\.|$)', engine['version_string'])
            require(engine_version is not None and engine_version.groups() == name.group(1, 2),
                    f'{prefix}: engineId version')
            require(record['calibrator']['version'] == source['calibrator']['version'] == version,
                    f'{prefix}: calibrator version')
            records.setdefault(engine_id, []).append(source)
            print(f'{label} capture record: {engine_id} ok')
    for value in sys.argv[3:]:
        engine_id, separator, exe = value.partition('=')
        require(separator and engine_id in records, f'unknown --exe engineId: {engine_id}')
        require(len(records[engine_id]) == 1, f'ambiguous --exe engineId: {engine_id}')
        require(sha(Path(exe)) == records[engine_id][0]['exeSha256'], f'{engine_id}: supplied exe sha256')
except (ValueError, KeyError, OSError, TypeError) as exc:
    sys.exit(f'render capture records: {exc}')
PY
if [[ ${#exes[@]} -gt 0 ]]; then
  for value in "${exes[@]}"; do
    engine_id="${value%%=*}"; exe="${value#*=}"
    record="$repo_root/eng/render-capture/linux/$engine_id.json"
    [[ -f "$record" ]] || record="$repo_root/eng/render-capture/windows/$engine_id.json"
    arch_args=()
    if [[ ! -f "$record" ]]; then
      record="$repo_root/eng/render-capture/macos/$engine_id.json"
      arch="$(python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["engine"]["platform"].removeprefix("macos-"))' "$record")"
      arch_args=(--arch "$arch")
    fi
    output="$(python3 -I "$calibrator" --verify-record "$record" --binary "$exe" --header "$header" "${arch_args[@]}")"
    printf '%s\n' "$output"
    python3 -I -c 'import re, sys
counts = re.findall(r"^verified: ([1-9][0-9]*)/([0-9]+)$", sys.stdin.read(), re.M)
sys.exit(0 if len(counts) == 1 and counts[0][0] == counts[0][1] else "expected all checks verified")' <<< "$output"
    if python3 -I -c 'import json, sys
r = json.load(open(sys.argv[1]))
sys.exit(0 if r["engine"]["platform"] == "windows-x86_64" and "canvas_texture_storage" in r else 1)' "$record"; then
      if ! python3 -I -B -c 'import runpy, sys
sys.path.insert(0, sys.argv.pop(1))
runpy.run_module("calibrate_canvas_textures", run_name="__main__")' "$(dirname "$calibrator")" \
          --binary "$exe" --base "$record" --verify; then
        echo "$engine_id: CanvasTexture verification failed; GSW must support PE --verify" >&2
        exit 1
      fi
    fi
  done
fi
