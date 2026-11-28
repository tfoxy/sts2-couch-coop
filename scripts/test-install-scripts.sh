#!/usr/bin/env bash
# Local fixtures only. Optional PowerShell tool provisioning requires explicit opt-in.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
tmp="$(mktemp -d)"
server_pid='' game_pid=''
cleanup() {
  [[ -z "$game_pid" ]] || { kill "$game_pid" 2>/dev/null || :; wait "$game_pid" 2>/dev/null || :; }
  [[ -z "$server_pid" ]] || { kill "$server_pid" 2>/dev/null || :; wait "$server_pid" 2>/dev/null || :; }
  rm -rf "$tmp"
}
trap cleanup EXIT
pass=0 fail=0
ok() {
  if "$@"; then printf 'PASS: %s\n' "$label"; pass=$((pass + 1));
  else printf 'FAIL: %s\n' "$label"; cat "$tmp/output" 2>/dev/null || :; fail=$((fail + 1)); fi
}
check() { label="$1"; shift; ok "$@"; }
mkdir -p "$tmp/web" "$tmp/home" "$tmp/downloads"
export HOME="$tmp/home" TMPDIR="$tmp/downloads"
python3 - "$tmp" <<'PY'
import hashlib, json, pathlib, sys, zipfile
root = pathlib.Path(sys.argv[1])
release = root / 'web/tfoxy/sts2-couch-coop/releases/download/v9.9.9'
release.mkdir(parents=True)
archive = release / 'couchcoop-v9.9.9.zip'
with zipfile.ZipFile(archive, 'w') as z:
    z.writestr('couchcoop/couchcoop.json', json.dumps({'id': 'couchcoop', 'version': '9.9.9'}))
    z.writestr('couchcoop/lanes/9.0.0/couchcoop.dll', 'fixture, not a game assembly')
    z.writestr('couchcoop/build-info.txt', 'fixture')
sums = release / 'couchcoop-v9.9.9.SHA256SUMS'
sums.write_text(hashlib.sha256(archive.read_bytes()).hexdigest() + '  ' + archive.name + '\n')
(root / 'good-sums').write_bytes(sums.read_bytes())
(root / 'good.zip').write_bytes(archive.read_bytes())
api = root / 'web/api/repos/tfoxy/sts2-couch-coop/releases/latest'
api.parent.mkdir(parents=True)
api.write_text('{"tag_name":"v9.9.9"}')
PY
# SimpleHTTPRequestHandler serves the fabricated release; one HEAD route models GitHub's redirect.
cat > "$tmp/server.py" <<'PY'
import http.server, pathlib, sys
class Handler(http.server.SimpleHTTPRequestHandler):
    def do_HEAD(self):
        if self.path == '/tfoxy/sts2-couch-coop/releases/latest':
            self.send_response(302)
            self.send_header('Location', '/tfoxy/sts2-couch-coop/releases/tag/v9.9.9')
            self.end_headers()
        else:
            super().do_HEAD()
    def log_message(self, *_):
        pass
server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
pathlib.Path(sys.argv[1]).write_text(str(server.server_port))
server.serve_forever()
PY
(cd "$tmp/web" && exec python3 "$tmp/server.py" "$tmp/port") > "$tmp/server.log" 2>&1 &
server_pid=$!
for _ in {1..100}; do [[ ! -s "$tmp/port" ]] || break; sleep 0.05; done
[[ -s "$tmp/port" ]] || { cat "$tmp/server.log"; exit 1; }
export COUCHCOOP_INSTALL_WEB_BASE="http://127.0.0.1:$(cat "$tmp/port")"
export COUCHCOOP_INSTALL_API_BASE="$COUCHCOOP_INSTALL_WEB_BASE/api"
sums="$tmp/web/tfoxy/sts2-couch-coop/releases/download/v9.9.9/couchcoop-v9.9.9.SHA256SUMS"

new_game() {
  game="$tmp/$leg/$1"
  mkdir -p "$game"
  printf '{}\n' > "$game/release_info.json"
  mods="$game/mods"
}
steam_library() {
  mkdir -p "$1/steamapps"
  printf '"AppState"\n{\n "installdir" "%s"\n}\n' "$2" > "$1/steamapps/appmanifest_2868840.acf"
}
run() {
  status=0
  if [[ "$leg" == ps1 ]]; then
    args=()
    while [[ $# -gt 0 ]]; do
      case "$1" in
        --game-path) args+=(-GamePath "$2"); shift 2 ;;
        --version) args+=(-Version "$2"); shift 2 ;;
        --uninstall) args+=(-Uninstall); shift ;;
        --help) args+=(-Help); shift ;;
        *) args+=("$1"); shift ;;
      esac
    done
    # The installer returns on failure, including through iex; a wrapper checks its error record.
    DOTNET_ROLL_FORWARD=Major "$pwsh" -NoProfile -File "$tmp/run.ps1" "$repo_root/scripts/install/install.ps1" "${args[@]}" > "$tmp/output" 2>&1 || status=$?
  else
    "$shell" "$repo_root/scripts/install/install.sh" "$@" > "$tmp/output" 2>&1 || status=$?
  fi
}
clean_temps() {
  [[ -z "$(find "$tmp" -name '.couchcoop-*' -print)" ]]
}
shared_cases() {
  export COUCHCOOP_INSTALL_STEAM_ROOTS="$tmp/$leg/no-steam"
  run --help
  check "$leg help" test "$status" -eq 0
  run --game-path "$tmp/$leg/missing"
  check "$leg missing game refused" test "$status" -ne 0
  check "$leg override hint" grep -Eqi 'game.?path' "$tmp/output"
  if [[ "$leg" == ps1 ]]; then
    COUCHCOOP_TEST_IEX=1 run
    check 'ps1 iex failure is reported' test "$status" -ne 0
    check 'ps1 iex failure keeps shell open' grep -q SHELL_REMAINED_OPEN "$tmp/output"
  fi
  new_game 'manual path with spaces'
  run --game-path "$game"
  check "$leg fresh install creates mods" test "$status" -eq 0
  check "$leg manifest installed" test -f "$mods/couchcoop/couchcoop.json"
  check "$leg installed version printed" grep -q '9.9.9' "$tmp/output"
  check "$leg Workshop rule printed" grep -q 'Leave both enabled' "$tmp/output"
  mkdir -p "$mods/couchcoop/lanes/0.0.1"
  touch "$mods/couchcoop/x.json" "$mods/couchcoop/lanes/0.0.1/old.dll"
  run --game-path "$game"
  check "$leg upgrade" test "$status" -eq 0
  check "$leg stale lane removed" test ! -e "$mods/couchcoop/lanes/0.0.1"
  check "$leg stray manifest removed" test ! -e "$mods/couchcoop/x.json"

  export COUCHCOOP_INSTALL_API_BASE="$COUCHCOOP_INSTALL_WEB_BASE/api-down"
  run --game-path "$game" --version v9.9.9
  check "$leg pinned version bypasses API" test "$status" -eq 0
  run --game-path "$game"
  check "$leg API failure uses redirect" test "$status" -eq 0
  export COUCHCOOP_INSTALL_API_BASE="$COUCHCOOP_INSTALL_WEB_BASE/api"
  run --game-path "$game" --version ../bad
  check "$leg invalid version refused" test "$status" -ne 0
  touch "$mods/couchcoop/keep-me"
  printf '%064d  couchcoop-v9.9.9.zip\n' 0 > "$sums"
  run --game-path "$game"
  check "$leg checksum mismatch refused" test "$status" -ne 0
  check "$leg mismatch preserves old copy" test -f "$mods/couchcoop/keep-me"
  printf '%064d  another.zip\n' 0 > "$sums"
  run --game-path "$game"
  check "$leg missing checksum line refused" test "$status" -ne 0
  cp "$tmp/good-sums" "$sums"
  check "$leg temp directories cleaned on failure" clean_temps

  for variant in extra-root missing-manifest wrong-version traversal; do
    python3 - "$tmp" "$variant" <<'PYFIXTURE'
import hashlib, pathlib, sys, zipfile
root = pathlib.Path(sys.argv[1])
release = root / 'web/tfoxy/sts2-couch-coop/releases/download/v9.9.9'
archive = release / 'couchcoop-v9.9.9.zip'
variant = sys.argv[2]
with zipfile.ZipFile(archive, 'w') as z:
    if variant != 'missing-manifest':
        version = '8.8.8' if variant == 'wrong-version' else '9.9.9'
        z.writestr('couchcoop/couchcoop.json', '{"version":"' + version + '"}')
    if variant == 'extra-root': z.writestr('extra.txt', 'extra')
    if variant == 'missing-manifest': z.writestr('couchcoop/file.dll', 'fixture')
    if variant == 'traversal': z.writestr('couchcoop/../../escaped', 'unsafe')
(release / 'couchcoop-v9.9.9.SHA256SUMS').write_text(hashlib.sha256(archive.read_bytes()).hexdigest() + '  ' + archive.name + '\n')
PYFIXTURE
    run --game-path "$game"
    check "$leg $variant archive refused" test "$status" -ne 0
    check "$leg $variant preserves old copy" test -f "$mods/couchcoop/keep-me"
  done
  cp "$tmp/good.zip" "${sums%/*}/couchcoop-v9.9.9.zip"
  cp "$tmp/good-sums" "$sums"
  if [[ "$leg" == ps1 ]]; then
    COUCHCOOP_TEST_FAIL_MOVE=1 run --game-path "$game"
  else
    mkdir -p "$tmp/fail-bin"
    cat > "$tmp/fail-bin/mv" <<'STUB'
#!/bin/sh
case $1 in */unpacked/couchcoop) exit 1 ;; esac
exec /bin/mv "$@"
STUB
    chmod +x "$tmp/fail-bin/mv"
    PATH="$tmp/fail-bin:$PATH" run --game-path "$game"
  fi
  check "$leg failed rename refused" test "$status" -ne 0
  check "$leg failed rename restores old copy" test -f "$mods/couchcoop/keep-me"
  check "$leg failed rename cleans staging and backup" clean_temps

  # Fail cleanup after deleting some old files, once the new install is in place.
  touch "$mods/couchcoop/old.dll"
  mkdir -p "$mods/couchcoop/locked"
  touch "$mods/couchcoop/locked/keep.dll"
  if [[ "$leg" == ps1 ]]; then
    COUCHCOOP_TEST_FAIL_REMOVE=1 run --game-path "$game"
  else
    mkdir -p "$tmp/fail-remove-bin"
    cat > "$tmp/fail-remove-bin/rm" <<'STUB'
#!/bin/sh
for path in "$@"; do
  case $path in
    */.couchcoop-old-*)
      /bin/rm -f "$path/couchcoop.json" "$path/old.dll" "$path/keep-me"
      exit 1 ;;
  esac
done
exec /bin/rm "$@"
STUB
    chmod +x "$tmp/fail-remove-bin/rm"
    PATH="$tmp/fail-remove-bin:$PATH" run --game-path "$game"
  fi
  check "$leg partial backup cleanup succeeds" test "$status" -eq 0
  check "$leg partial backup cleanup keeps complete new install" python3 - "$mods/couchcoop" "$tmp/good.zip" <<'PYINSTALL'
import pathlib, sys, zipfile
installed = pathlib.Path(sys.argv[1])
with zipfile.ZipFile(sys.argv[2]) as archive:
    expected = {name[len('couchcoop/'):]: archive.read(name) for name in archive.namelist() if not name.endswith('/')}
actual = {str(path.relative_to(installed)): path.read_bytes() for path in installed.rglob('*') if path.is_file()}
assert actual == expected, (actual.keys(), expected.keys())
PYINSTALL
  check "$leg partial backup cleanup removes old markers from target" test ! -e "$mods/couchcoop/locked"
  leftover="$(find "$mods" -maxdepth 1 -name '.couchcoop-old-*' -print)"
  check "$leg leftover backup path is present" test -n "$leftover"
  check "$leg partial backup remains" test -f "$leftover/locked/keep.dll"
  check "$leg partial backup lost its manifest" test ! -e "$leftover/couchcoop.json"
  check "$leg partial backup cleanup warns" grep -qi warning "$tmp/output"
  check "$leg warning names leftover backup" grep -qF "$leftover" "$tmp/output"
  check "$leg cleanup failure still prints success" grep -q 'Installed CouchCoop 9.9.9' "$tmp/output"
  check "$leg cleanup failure still prints Workshop rule" grep -q 'Leave both enabled' "$tmp/output"
  if [[ -n "$leftover" ]]; then rm -rf "$leftover"; fi
  check "$leg backup cleanup fixture leaves no temporary directories" clean_temps
  # Keep later cases independent if this regression check fails.
  run --game-path "$game"
  touch "$mods/couchcoop/keep-me"

  # Only a harmless copied sleep process runs; no game or real Steam directory is used.
  cp "$(command -v sleep)" "$game/SlayTheSpire2"
  "$game/SlayTheSpire2" 120 & game_pid=$!
  sleep 0.1
  run --game-path "$game"
  check "$leg target game running refused" test "$status" -ne 0
  run --game-path "$game" --uninstall
  check "$leg running uninstall refused" test "$status" -ne 0
  check "$leg running refusal preserves old copy" test -f "$mods/couchcoop/keep-me"
  rm "$game/SlayTheSpire2"
  run --game-path "$game" --uninstall
  check "$leg unlinked running game refuses uninstall" test "$status" -ne 0
  check "$leg unlinked running game preserves old copy" test -f "$mods/couchcoop/keep-me"
  kill "$game_pid"; wait "$game_pid" 2>/dev/null || :; game_pid=''
  mkdir -p "$tmp/$leg/other"
  cp "$(command -v sleep)" "$tmp/$leg/other/SlayTheSpire2"
  "$tmp/$leg/other/SlayTheSpire2" 120 & game_pid=$!
  run --game-path "$game"
  check "$leg another install running is allowed" test "$status" -eq 0
  kill "$game_pid"; wait "$game_pid" 2>/dev/null || :; game_pid=''

  run --game-path "$game" --uninstall
  check "$leg uninstall" test "$status" -eq 0
  check "$leg uninstall removes only mod" test ! -e "$mods/couchcoop"
  check "$leg uninstall keeps game" test -f "$game/release_info.json"
  run --game-path "$game" --uninstall
  check "$leg absent uninstall is friendly" grep -qi 'not installed' "$tmp/output"
  mkdir -p "$tmp/$leg/developer-mod"
  ln -s "$tmp/$leg/developer-mod" "$mods/couchcoop"
  run --game-path "$game"
  check "$leg symlinked mod refused" test "$status" -ne 0
  run --game-path "$game" --uninstall
  check "$leg symlinked mod uninstall refused" test "$status" -ne 0
  rm "$mods/couchcoop"
  rmdir "$mods"
  ln -s "$tmp/$leg/developer-mod" "$mods"
  run --game-path "$game"
  check "$leg symlinked mods refused" test "$status" -ne 0
  rm "$mods"

  for layout in native flatpak second-library; do
    root="$tmp/$leg/$layout Steam"
    library="$root"
    if [[ "$layout" == second-library ]]; then library="$tmp/$leg/Second Library"; fi
    new_game "${library#"$tmp/$leg/"}/steamapps/common/Slay the Spire 2"
    steam_library "$library" 'Slay the Spire 2'
    mkdir -p "$root/steamapps"
    printf '"libraryfolders"\n{\n "0"\n {\n "path" "Q:\\\\Missing"\n }\n "1"\n {\n "path" "%s"\n }\n}\n' "$library" > "$root/steamapps/libraryfolders.vdf"
    export COUCHCOOP_INSTALL_STEAM_ROOTS="$tmp/$leg/absent:$root"
    run
    check "$leg $layout Steam discovery" test "$status" -eq 0
    check "$leg $layout destination" test -f "$mods/couchcoop/couchcoop.json"
    if [[ "$leg" == ps1 && "$layout" == second-library ]]; then
      COUCHCOOP_TEST_IEX=1 run
      check 'ps1 iex install succeeds' test "$status" -eq 0
      check 'ps1 iex success keeps shell open' grep -q SHELL_REMAINED_OPEN "$tmp/output"
    fi
  done
  for bundle in 'Slay the Spire 2.app' 'SlayTheSpire2.app'; do
    new_game "mac-$bundle"
    mkdir -p "$game/$bundle/Contents/MacOS"
    # A binary in the bundle is enough even without release_info.json.
    rm "$game/release_info.json"
    touch "$game/$bundle/Contents/MacOS/SlayTheSpire2"
    mods="$game/$bundle/Contents/MacOS/mods"
    run --game-path "$game"
    check "$leg $bundle layout" test "$status" -eq 0
    check "$leg $bundle destination" test -f "$mods/couchcoop/couchcoop.json"
    check "$leg $bundle no outer mods" test ! -e "$game/mods"
  done
  check "$leg all staging directories cleaned" clean_temps
}

pwsh="$(command -v pwsh || :)"
if [[ -z "$pwsh" && "${COUCHCOOP_INSTALL_TEST_PWSH:-}" == install ]]; then
  # These are the suite's only network operations, explicitly opt-in.
  # Pin a compatible tool if the newest package lacks tool metadata.
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
  if dotnet tool install --tool-path "$tmp/pwsh-tool" PowerShell > "$tmp/pwsh-install.log" 2>&1 ||
      dotnet tool install --tool-path "$tmp/pwsh-tool" PowerShell --version 7.4.6 >> "$tmp/pwsh-install.log" 2>&1; then
    pwsh="$tmp/pwsh-tool/pwsh"
  else
    cat "$tmp/pwsh-install.log"
    check 'PowerShell tool provisioning' false
  fi
fi

leg=sh shell=sh
shared_cases
if command -v dash >/dev/null 2>&1; then
  leg=dash shell=dash
  shared_cases
fi
if [[ -n "$pwsh" ]]; then
  cat > "$tmp/run.ps1" <<'PSWRAPPER'
param([string] $Installer, [string] $GamePath, [string] $Version, [switch] $Uninstall, [switch] $Help)
$options = @{}
foreach ($key in @('GamePath', 'Version', 'Uninstall', 'Help')) {
    if ($PSBoundParameters.ContainsKey($key)) { $options[$key] = $PSBoundParameters[$key] }
}
if ($env:COUCHCOOP_TEST_FAIL_REMOVE) {
    function Remove-Item {
        param([string] $LiteralPath, [switch] $Recurse, [switch] $Force)
        if ((Split-Path -Leaf $LiteralPath) -like '.couchcoop-old-*') {
            foreach ($file in @('couchcoop.json', 'old.dll', 'keep-me')) {
                Microsoft.PowerShell.Management\Remove-Item -LiteralPath (Join-Path $LiteralPath $file) -Force
            }
            throw 'Fixture: backup cleanup failed after deleting some files.'
        }
        Microsoft.PowerShell.Management\Remove-Item -LiteralPath $LiteralPath -Recurse:$Recurse -Force:$Force
    }
}
if ($env:COUCHCOOP_TEST_FAIL_MOVE) {
    function Move-Item {
        param([string] $LiteralPath, [string] $Destination)
        if ($LiteralPath -like '*/unpacked/couchcoop') { throw 'Fixture: forced rename failure.' }
        Microsoft.PowerShell.Management\Move-Item -LiteralPath $LiteralPath -Destination $Destination
    }
}
$failed = $false
$source = Get-Content -LiteralPath $Installer -Raw
& {
    if ($env:COUCHCOOP_TEST_IEX) { Invoke-Expression $source }
    else { & ([scriptblock]::Create($source)) @options }
} 2>&1 | ForEach-Object {
    if ($_ -is [Management.Automation.ErrorRecord]) { $failed = $true }
    Write-Output $_
}
Write-Output SHELL_REMAINED_OPEN
if ($failed) { exit 1 }
PSWRAPPER
  printf 'RUN: PowerShell fixtures (%s)\n' "$pwsh"
  leg=ps1
  shared_cases
else
  printf 'SKIP: PowerShell fixtures (pwsh not found; set COUCHCOOP_INSTALL_TEST_PWSH=install to provision it).\n'
fi
printf '\ninstall-scripts: %d passed, %d failed\n' "$pass" "$fail"
[[ "$fail" -eq 0 ]]
