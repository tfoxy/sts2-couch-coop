#!/usr/bin/env bash
# Synthetic release-record checks: no game, toolchain or calibration work required.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/couch/scripts/lib" "$work/couch/eng/render-capture/"{linux,windows,macos} "$work/gsw/render-stream/capture/tools"
cp "$here/check-render-capture-records.sh" "$work/couch/scripts/"
cp "$here/lib/renderer-source-roots.sh" "$work/couch/scripts/lib/"
calibrator="$work/gsw/render-stream/capture/tools/calibrate.py"
cat > "$calibrator" <<'PY'
import hashlib, json, sys
from pathlib import Path
CALIBRATOR_VERSION = "9"
if __name__ == '__main__':
    assert '--header' in sys.argv
    record = Path(sys.argv[sys.argv.index('--verify-record') + 1])
    engine = json.loads(record.read_text())['engine']
    assert record.parent.name == engine['platform'].split('-')[0]
    binary = Path(sys.argv[sys.argv.index('--binary') + 1])
    assert hashlib.sha256(binary.read_bytes()).hexdigest() == engine.get('file_sha256', engine['sha256'])
    if record.parent.name == 'macos':
        assert sys.argv[sys.argv.index('--arch') + 1] == engine['platform'][6:]
    print('verified: 14/14')
PY
canvas_calibrator="$work/gsw/render-stream/capture/tools/calibrate_canvas_textures.py"
cat > "$canvas_calibrator" <<'PY'
import argparse, json, os
from pathlib import Path
import calibrate
parser = argparse.ArgumentParser()
parser.add_argument('--binary', required=True)
parser.add_argument('--base', type=Path, required=True)
parser.add_argument('--verify', action='store_true', required=True)
args = parser.parse_args()
record = json.loads(args.base.read_text())
assert record['engine']['platform'] == 'windows-x86_64'
assert record['canvas_texture_storage']['version'] == 1
if os.environ.get('CAPTURE_TEST_CANVAS_FAIL'):
    parser.exit(1, 'synthetic CanvasTexture mismatch\n')
print('CanvasTexture verified')
PY
printf 'exe' > "$work/engine.exe"
printf 'linux-exe' > "$work/engine-linux"
printf 'macos-exe' > "$work/engine-macos"
printf 'header' > "$work/header.h"
windows_id=megadot-4.5.1-m12-aaaaaaaa
linux_id=megadot-4.5.1-m14-dddddddd
arm64_id=megadot-4.5.1-m14-bbbbbbbb
x86_64_id=megadot-4.5.1-m14-cccccccc
reset_fixture() {
  rm -f "$work/couch/eng/render-capture/"{linux,windows,macos}/*.json
  sed -i -e 's/CALIBRATOR_VERSION = "10"/CALIBRATOR_VERSION = "9"/' \
    -e 's/verified: 13\/14/verified: 14\/14/' "$calibrator"
  python3 -I - "$work" "$windows_id" "$linux_id" "$arm64_id" "$x86_64_id" <<'PY'
import hashlib, json, sys
from pathlib import Path
work = Path(sys.argv[1])
root = work / 'couch/eng/render-capture'
for os, engine_id, version, binary in [('windows', sys.argv[2], 12, 'engine.exe'), ('linux', sys.argv[3], 14, 'engine-linux'),
    ('macos', sys.argv[4], 14, 'engine-macos'), ('macos', sys.argv[5], 14, 'engine-macos')]:
    engine = dict(platform=f'{os}-x86_64', sha256=hashlib.sha256((work / binary).read_bytes()).hexdigest(),
                  version_string=f'MegaDot v4.5.1.m.{version}.mono.custom_build')
    if os == 'windows':
        engine.update(size_of_image=8192, image_base='0x140000000', time_date_stamp=123, codeview_id='a'*32 + ':1', image_sha256='a'*64)
    elif os == 'macos':
        arm64 = engine_id == sys.argv[4]
        engine.update(platform='macos-arm64' if arm64 else 'macos-x86_64', uuid=('b' if arm64 else 'c')*32,
                      cputype=0x100000c if arm64 else 0x1000007, cpusubtype=0 if arm64 else 3,
                      slice_offset=16 if arm64 else 32, slice_size=3, file_sha256=engine['sha256'], sha256='a'*64)
    else:
        engine['build_id'] = 'd'*40
    record = dict(engine=engine, calibrator=dict(version='9', header_sha256='e'*64))
    data = json.dumps(record).encode()
    source = dict(schema='couchcoop-render-capture-record-source/2', engineId=engine_id, platform=engine['platform'],
        gameBuildsSeen=[dict(gameBuild='v0.0.1', steamBuildId='123', basis='Synthetic fixture.')],
        exeSha256=engine.get('file_sha256', engine['sha256']), recordSha256=hashlib.sha256(data).hexdigest(),
        calibrator=dict(version='9', headerSha256='e'*64, gswCommit='a'*40))
    if os == 'windows':
        source['peIdentity'] = {k: engine[k] for k in ('size_of_image', 'time_date_stamp', 'codeview_id', 'image_sha256')}
    elif os == 'macos':
        source['machoIdentity'] = {k: engine[k] for k in ('uuid', 'cputype', 'cpusubtype', 'slice_offset', 'slice_size', 'sha256', 'file_sha256')}
    else:
        source['elfIdentity'] = dict(build_id=engine['build_id'])
    (root / os / f'{engine_id}.json').write_bytes(data)
    (root / os / f'{engine_id}.source.json').write_text(json.dumps(source))
PY
}
mutate() {
  set -- "$1" "${2:-windows}"
  python3 -I - "$work/couch/eng/render-capture/${2%%-*}" "$1" "$2" "$windows_id" "$linux_id" "$arm64_id" "$x86_64_id" <<'PY'
import hashlib, json, sys
from pathlib import Path
root = Path(sys.argv[1]); mode, target = sys.argv[2:4]
engine_id = dict(windows=sys.argv[4], linux=sys.argv[5], **{'macos-arm64': sys.argv[6], 'macos-x86_64': sys.argv[7]})[target]
record_path = root / f'{engine_id}.json'; source_path = root / f'{engine_id}.source.json'
record = json.loads(record_path.read_text()); source = json.loads(source_path.read_text())
engine = record['engine']
if mode == 'sha': record['extra'] = True
elif mode.startswith('canvas'):
    storage = dict(version=1, **{'global': 0x140000000})
    for backend in ('rd', 'gles3'):
        storage.update({f'{backend}_{key}': value for key, value in dict(vptr=0x140001ff8,
            owner=16, stride=64, validator=56, diffuse=0, normal=8, specular=16, filter=44, repeat=48).items()})
    if mode.startswith('canvas-misaligned-'): storage[mode.removeprefix('canvas-misaligned-')] += 1
    elif mode.startswith('canvas-outside-'): storage[mode.removeprefix('canvas-outside-')] = 0x140002000
    elif mode.startswith('canvas-below-'): storage[mode.removeprefix('canvas-below-')] = 0x13ffffff8
    elif mode == 'canvas-version': storage['version'] = 2
    elif mode == 'canvas-missing': del storage['rd_filter']
    elif mode == 'canvas-negative': storage['rd_owner'] = -1
    elif mode == 'canvas-float': storage['rd_stride'] = 64.0
    elif mode == 'canvas-bool': storage['rd_filter'] = True
    elif mode == 'canvas-string': storage['global'] = '0x140000000'
    record['canvas_texture_storage'] = None if mode == 'canvas-null' else storage
elif mode == 'platform': record['engine']['platform'] = source['platform'] = 'unsupported-x86_64'
elif mode == 'identity': source['elfIdentity']['build_id'] = 'f'*40
elif mode.startswith('pe-'):
    key = mode[3:]
    source['peIdentity'][key] = 'wrong' if isinstance(source['peIdentity'][key], str) else 0
elif mode.startswith('macho-'):
    key = mode[6:]
    source['machoIdentity'][key] = 'wrong' if isinstance(source['machoIdentity'][key], str) else -1
elif mode in ('uuid', 'cputype', 'cpusubtype', 'slice_offset', 'slice_size', 'slice-sha', 'file-sha'):
    key = {'slice-sha': 'sha256', 'file-sha': 'file_sha256'}.get(mode, mode)
    value = '' if isinstance(engine[key], str) else -1
    engine[key] = source['machoIdentity'][key] = value
    if key == 'file_sha256': source['exeSha256'] = value
elif mode == 'build-id': record['engine']['build_id'] = source['elfIdentity']['build_id'] = ''
elif mode == 'codeview': record['engine']['codeview_id'] = source['peIdentity']['codeview_id'] = None
elif mode == 'header': source['calibrator']['headerSha256'] = 'f'*64
elif mode == 'schema': source['schema'] = 'couchcoop-render-capture-record-source/1'
elif mode == 'engine-id': source['engineId'] = 'other'
elif mode == 'exe': source['exeSha256'] = 'b'*64
elif mode == 'version': record['calibrator']['version'] = source['calibrator']['version'] = '8'
elif mode == 'source-version': source['calibrator']['version'] = '8'
elif mode == 'engine-version': record['engine']['version_string'] = 'MegaDot v4.5.1.m.99.mono.custom_build'
elif mode == 'provenance': source['gameBuildsSeen'].append(dict(gameBuild='v9.9.9', steamBuildId='unknown', basis='Unrelated release.'))
elif mode in ('name', 'id8', 'duplicate'):
    if mode == 'name': renamed = 'nightly'
    elif mode == 'id8': renamed = engine_id[:-8] + 'ffffffff'
    else: renamed = engine_id.replace('-m12-', '-m13-').replace('-m14-', '-m15-')
    if mode != 'duplicate':
        record_path.unlink(); source_path.unlink()
    record_path = root / f'{renamed}.json'; source_path = root / f'{renamed}.source.json'
    source['engineId'] = renamed
else: raise ValueError(mode)
data = json.dumps(record).encode()
if mode != 'sha': source['recordSha256'] = hashlib.sha256(data).hexdigest()
record_path.write_bytes(data); source_path.write_text(json.dumps(source))
PY
}
run() { COUCHCOOP_SCENEWIRE_ROOT="$work/gsw" bash "$work/couch/scripts/check-render-capture-records.sh" "$@" > "$work/output" 2>&1; }
checks=0
accept() { if ! run "$@"; then cat "$work/output"; exit 1; fi; checks=$((checks+1)); }
reject() {
  local reason="$1"; shift
  if run "$@"; then echo "FAIL: accepted $reason" >&2; exit 1; fi
  grep -q -- "$reason" "$work/output" || { cat "$work/output"; exit 1; }
  checks=$((checks+1))
}
reset_fixture; accept
[[ "$(wc -l < "$work/output")" -eq 4 ]]
grep -qx "Linux capture record: $linux_id ok" "$work/output"
grep -qx "Windows capture record: $windows_id ok" "$work/output"
grep -qx "macOS capture record: $arm64_id ok" "$work/output"
grep -qx "macOS capture record: $x86_64_id ok" "$work/output"
accept --exe "$arm64_id=$work/engine-macos" --exe "$x86_64_id=$work/engine-macos" \
  --exe "$windows_id=$work/engine.exe" --exe "$linux_id=$work/engine-linux" --header "$work/header.h"
reject '--header is required' --exe "$windows_id=$work/engine.exe"
reject 'unknown --exe engineId: stable' --exe "stable=$work/engine.exe" --header "$work/header.h"
reject 'unknown --exe engineId' --exe "$windows_id" --header "$work/header.h"
reset_fixture
printf 'wrong exe' > "$work/wrong.exe"
reject 'supplied exe sha256' --exe "$windows_id=$work/wrong.exe" --header "$work/header.h"
reset_fixture
sed -i 's/CALIBRATOR_VERSION = "9"/CALIBRATOR_VERSION = "10"/' "$calibrator"
reject 'calibrator version'
reset_fixture
sed -i 's/verified: 14\/14/verified: 13\/14/' "$calibrator"
reject 'expected all checks verified' --exe "$windows_id=$work/engine.exe" --header "$work/header.h"
reset_fixture
sed -i 's/verified: 14\/14/verified: 37\/37/' "$calibrator"
accept --exe "$windows_id=$work/engine.exe" --header "$work/header.h"
sed -i 's/verified: 37\/37/verified: 14\/14/' "$calibrator"
reset_fixture; mutate canvas; accept
accept --exe "$windows_id=$work/engine.exe" --header "$work/header.h"
grep -qx 'CanvasTexture verified' "$work/output"
checks=$((checks+1))
export CAPTURE_TEST_CANVAS_FAIL=1
reject 'synthetic CanvasTexture mismatch' --exe "$windows_id=$work/engine.exe" --header "$work/header.h"
unset CAPTURE_TEST_CANVAS_FAIL
# An old tool without PE/--verify support must fail rather than silently skip verification.
cp "$canvas_calibrator" "$work/canvas-clean"
printf 'import sys\nsys.exit("PE calibration unsupported")\n' > "$canvas_calibrator"
reject 'GSW must support PE --verify' --exe "$windows_id=$work/engine.exe" --header "$work/header.h"
rm "$canvas_calibrator"
reject 'GSW must support PE --verify' --exe "$windows_id=$work/engine.exe" --header "$work/header.h"
cp "$work/canvas-clean" "$canvas_calibrator"
for key in global rd_vptr gles3_vptr; do
  for mode in misaligned outside below; do
    reset_fixture; mutate "canvas-$mode-$key"; reject "CanvasTexture $key must be 8-aligned and inside the image"
  done
done
for pair in 'version:storage version' 'missing:storage fields' 'null:storage fields' \
  'negative:rd_owner must be a non-negative integer' 'float:rd_stride must be a non-negative integer' \
  'bool:rd_filter must be a non-negative integer' 'string:global must be a non-negative integer'; do
  reset_fixture; mutate "canvas-${pair%%:*}"; reject "CanvasTexture ${pair#*:}"
done
for target in linux windows macos-arm64 macos-x86_64; do
  os="${target%%-*}"
  for pair in 'sha:record sha256' 'platform:platform' 'schema:source schema' 'engine-id:source engineId' \
    'exe:exe sha256' 'version:calibrator version' 'source-version:calibrator version' \
    'name:invalid engineId name' 'id8:engineId id8' 'duplicate:duplicate engine identity' 'engine-version:engineId version'; do
    reset_fixture; mutate "${pair%%:*}" "$target"; reject "${pair#*:}"
  done
  reset_fixture; mutate provenance "$target"; accept
  case "$target" in
    linux) engine_id="$linux_id" ;; windows) engine_id="$windows_id" ;;
    macos-arm64) engine_id="$arm64_id" ;; macos-x86_64) engine_id="$x86_64_id" ;;
  esac
  reset_fixture
  rm "$work/couch/eng/render-capture/$os/$engine_id.json"
  reject 'orphan source record'
  reset_fixture
  rm "$work/couch/eng/render-capture/$os/$engine_id.source.json"
  reject "$engine_id.source.json"
  reset_fixture
  reject 'supplied exe sha256' --exe "$engine_id=$work/wrong.exe" --header "$work/header.h"
done
for key in size_of_image time_date_stamp codeview_id image_sha256; do
  reset_fixture; mutate "pe-$key"; reject "PE $key"
done
reset_fixture; mutate codeview; reject 'invalid PE codeview_id'
for pair in 'identity:GNU build-id' 'build-id:invalid GNU build-id' 'header:calibrator header sha256'; do
  reset_fixture; mutate "${pair%%:*}" linux; reject "${pair#*:}"
done

for target in macos-arm64 macos-x86_64; do
  for key in uuid cputype cpusubtype slice_offset slice_size sha256 file_sha256; do
    reset_fixture; mutate "macho-$key" "$target"; reject "Mach-O $key"
  done
  for pair in 'uuid:invalid Mach-O UUID' 'cputype:Mach-O cputype' 'cpusubtype:Mach-O cpusubtype' \
    'slice_offset:invalid Mach-O slice range' 'slice_size:invalid Mach-O slice range' \
    'slice-sha:invalid Mach-O sha256' 'file-sha:invalid Mach-O file_sha256' 'header:calibrator header sha256'; do
    reset_fixture; mutate "${pair%%:*}" "$target"; reject "${pair#*:}"
  done
done

# Exercise calibration writes in the same isolated fixture; no executable or committed record is changed.
cp "$here/calibrate-windows-capture.sh" "$here/calibrate-capture.sh" "$work/couch/scripts/"
reset_fixture
cp "$work/couch/eng/render-capture/windows/$windows_id.json" "$work/calibration-template"
rm "$work/couch/eng/render-capture/windows/"*.json
cat > "$calibrator" <<'PY_CALIBRATOR'
import json, os, sys
from pathlib import Path
CALIBRATOR_VERSION = "9"
data = Path(os.environ['CAPTURE_TEST_RECORD']).read_bytes()
if '--out' in sys.argv:
    Path(sys.argv[sys.argv.index('--out') + 1]).write_bytes(data)
elif '--pe-identity' in sys.argv:
    print(json.dumps(json.loads(data)['engine']))
else:
    print('verified: 14/14')
PY_CALIBRATOR
# This legacy calibration fixture deliberately exercises the refusal fallback.
printf 'import sys\nsys.exit("canvas calibration refused: synthetic unsupported PE shape")\n' > "$canvas_calibrator"
git -C "$work/gsw" init -q
git -C "$work/gsw" -c user.email=t@t -c user.name=t add -A
git -C "$work/gsw" -c user.email=t@t -c user.name=t commit -qm fixture
calibrate() {
  CAPTURE_TEST_RECORD="$work/calibration-template" COUCHCOOP_SCENEWIRE_ROOT="$work/gsw" \
    bash "$work/couch/scripts/calibrate-windows-capture.sh" --exe "$work/engine.exe" \
    --header "$work/header.h" --game-build "$1" --steam-build "$2" > "$work/output" 2>&1
}
calibrate v9.9.1 101
cmp "$work/calibration-template" "$work/couch/eng/render-capture/windows/$windows_id.json"
checks=$((checks+1))
python3 -I - "$work/couch/eng/render-capture/windows/$windows_id.source.json" <<'PY_SOURCE'
import json, sys
from pathlib import Path
path = Path(sys.argv[1])
source = json.loads(path.read_text())
assert source['schema'] == 'couchcoop-render-capture-record-source/2'
assert source['gameBuildsSeen'] == [dict(gameBuild='v9.9.1', steamBuildId='101',
                                      basis='Executable calibrated and verified offline.')]
assert source['provenance']['canvasTextureStorage'] == dict(status='refused',
    reason='canvas calibration refused: synthetic unsupported PE shape')
source['provenance'] = dict(preserved='original source')
source['calibrator']['gswCommit'] = 'b'*40
path.write_text(json.dumps(source, indent=2) + '\n')
PY_SOURCE
calibrate v9.9.2 102
cmp "$work/calibration-template" "$work/couch/eng/render-capture/windows/$windows_id.json"
python3 -I - "$work/couch/eng/render-capture/windows/$windows_id.source.json" <<'PY_SOURCE'
import json, sys
from pathlib import Path
source = json.loads(Path(sys.argv[1]).read_text())
assert [(s['gameBuild'], s['steamBuildId']) for s in source['gameBuildsSeen']] == [('v9.9.1', '101'), ('v9.9.2', '102')]
assert source['provenance'] == dict(preserved='original source')
assert source['calibrator']['gswCommit'] == 'b'*40
PY_SOURCE
checks=$((checks+1))
cp "$work/couch/eng/render-capture/windows/$windows_id.source.json" "$work/source-before"
calibrate v9.9.2 102
cmp "$work/source-before" "$work/couch/eng/render-capture/windows/$windows_id.source.json"
checks=$((checks+1))
printf ' ' >> "$work/calibration-template"
if calibrate v9.9.3 103; then echo 'FAIL replaced an existing engine record' >&2; exit 1; fi
grep -q 'existing engine record differs' "$work/output"
cmp "$work/source-before" "$work/couch/eng/render-capture/windows/$windows_id.source.json"
checks=$((checks+1))
echo "render capture records: $checks checks passed"
"$here/test-calibrate-capture.sh"
