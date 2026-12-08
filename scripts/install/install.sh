#!/bin/sh
# Install a GitHub release into a local Slay the Spire 2 install.
# Test-only overrides: COUCHCOOP_INSTALL_WEB_BASE, COUCHCOOP_INSTALL_API_BASE,
# COUCHCOOP_INSTALL_STEAM_ROOTS (colon-separated paths, replacing discovery roots).
# Keep execution at the end: an incomplete download must not start an install.

main() {
    set -eu
    game_path='' version='' uninstall=false stage='' old='' target=''
    web=${COUCHCOOP_INSTALL_WEB_BASE:-https://github.com}
    api=${COUCHCOOP_INSTALL_API_BASE:-https://api.github.com}
    repo=tfoxy/sts2-couch-coop

    fail() { printf 'CouchCoop: %s\n' "$*" >&2; exit 1; }
    cleanup() {
        result=$?
        trap - 0 HUP INT TERM
        # A failed rename must put the previous install back.
        if [ -n "$old" ] && [ -d "$old" ]; then
            rm -rf "$target"
            if ! mv "$old" "$target"; then
                printf 'CouchCoop: restore failed; previous copy is at %s\n' "$old" >&2
                result=1
            fi
        fi
        [ -z "$stage" ] || rm -rf "$stage"
        exit "$result"
    }
    trap cleanup 0
    trap 'exit 130' HUP INT TERM

    while [ "$#" -gt 0 ]; do
        case $1 in
            --game-path|--version)
                [ "$#" -ge 2 ] || fail "$1 needs a value."
                case $1 in --game-path) game_path=$2 ;; --version) version=$2 ;; esac
                shift 2 ;;
            --uninstall) uninstall=true; shift ;;
            --help|-h)
                printf '%s\n' 'Usage: install.sh [--game-path DIR] [--version vX.Y.Z] [--uninstall]' \
                    'Close the game before installing, updating or uninstalling.'
                return ;;
            *) fail "Unknown option: $1 (try --help)." ;;
        esac
    done

    # Steam stores the values we need as quoted key/value pairs.
    vdf_value() {
        sed -n 's/^[[:space:]]*"'"$1"'"[[:space:]]*"\([^"]*\)".*/\1/p' "$2" | sed 's/\\\\/\\/g'
    }
    valid_install() {
        [ -d "$1" ] && { [ -f "$1/release_info.json" ] || [ -f "$1/SlayTheSpire2" ] ||
            [ -f "$1/SlayTheSpire2.exe" ] || [ -f "$1/Slay the Spire 2.app/Contents/MacOS/SlayTheSpire2" ] ||
            [ -f "$1/SlayTheSpire2.app/Contents/MacOS/SlayTheSpire2" ]; }
    }
    if [ -z "$game_path" ]; then
        if [ "${COUCHCOOP_INSTALL_STEAM_ROOTS+x}" = x ]; then
            roots=$(printf '%s' "$COUCHCOOP_INSTALL_STEAM_ROOTS" | tr ':' '\n')
        else
            case $(uname -s) in
                Darwin) roots="$HOME/Library/Application Support/Steam" ;;
                *)
                    # Steam keeps two links under ~/.steam/ to wherever it is installed (distribution
                    # packages may install outside ~/.local/share), so both are searched.
                    roots=$HOME/.local/share/Steam
                    for alias in root steam; do
                        roots=$(printf '%s\n%s' "$roots" "$HOME/.steam/$alias")
                    done
                    roots=$(printf '%s\n%s' "$roots" "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam") ;;
            esac
        fi
        saved_ifs=$IFS
        IFS='
'
        for root in $roots; do
            libraries=$root
            if [ -f "$root/steamapps/libraryfolders.vdf" ]; then
                libraries=$(printf '%s\n' "$root"; vdf_value path "$root/steamapps/libraryfolders.vdf")
            fi
            for library in $libraries; do
                manifest=$library/steamapps/appmanifest_2868840.acf
                [ -f "$manifest" ] || continue
                install_dir=$(vdf_value installdir "$manifest" | head -n 1)
                [ -n "$install_dir" ] || continue
                candidate=$library/steamapps/common/$install_dir
                if valid_install "$candidate"; then game_path=$candidate; break; fi
            done
            [ -z "$game_path" ] || break
        done
        IFS=$saved_ifs
    fi
    valid_install "$game_path" || fail 'Game not found. Use --game-path DIR to select its install folder.'
    game_path=$(cd "$game_path" && pwd -P)
    mods=$game_path/mods
    for bundle in "$game_path"/*.app; do
        if [ -d "$bundle/Contents/MacOS" ]; then mods=$bundle/Contents/MacOS/mods; break; fi
    done
    target=$mods/couchcoop
    [ ! -L "$mods" ] && [ ! -L "$target" ] || fail 'mods or mods/couchcoop is a symlink (developer setup); refusing to change it.'

    check_running() {
        if [ -d /proc ]; then
            for executable in /proc/[0-9]*/exe; do
                running=$(readlink "$executable" 2>/dev/null || :)
                running=${running%' (deleted)'}
                case $running in
                    "$game_path"/SlayTheSpire2|"$game_path"/SlayTheSpire2.exe|"$game_path"/*.app/Contents/MacOS/SlayTheSpire2)
                        fail 'The game is running from this install. Close it first.' ;;
                esac
            done
        else
            running=$(ps -axo pid=,comm=)
            if printf '%s\n' "$running" | sed 's/^[[:space:]]*[0-9][0-9]*[[:space:]]*//' |
                awk -v prefix="$game_path/" 'index($0, prefix) == 1 && /\/SlayTheSpire2(\.exe)?$/ { found=1 } END { exit !found }'; then
                fail 'The game is running from this install. Close it first.'
            fi
        fi
    }
    if "$uninstall"; then
        check_running
        if [ -e "$target" ]; then
            rm -rf "$target"
            printf 'Uninstalled CouchCoop from %s\n' "$target"
        else
            printf 'CouchCoop is not installed at %s\n' "$target"
        fi
        return
    fi

    if command -v curl >/dev/null 2>&1; then
        download() { curl -fsSL --connect-timeout 15 --max-time 600 "$1" -o "$2"; }
        latest_location() { curl -fsSI --connect-timeout 15 --max-time 30 "$web/$repo/releases/latest"; }
    elif command -v wget >/dev/null 2>&1; then
        download() { wget -q -T 60 -O "$2" "$1"; }
        latest_location() { wget --spider --server-response --max-redirect=0 -T 30 "$web/$repo/releases/latest" 2>&1 || :; }
    else
        fail 'Install curl or wget first.'
    fi
    mkdir -p "$mods"
    stage=$(mktemp -d "$mods/.couchcoop-install-XXXXXXXX")
    if [ -z "$version" ]; then
        if download "$api/repos/$repo/releases/latest" "$stage/latest.json"; then
            version=$(sed -n 's/.*"tag_name"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$stage/latest.json")
        else
            version=$(latest_location | sed -n 's/^[[:space:]]*[Ll]ocation:[[:space:]]*.*\/releases\/tag\/\([^[:space:]]*\).*/\1/p' | tr -d '\r' | head -n 1)
        fi
    fi
    printf '%s\n' "$version" | grep -Eq '^v[0-9]+\.[0-9]+\.[0-9]+$' || fail 'Could not resolve a valid release tag (expected vX.Y.Z).'
    archive=couchcoop-$version.zip
    base=$web/$repo/releases/download/$version
    download "$base/$archive" "$stage/$archive" || fail 'Could not download the release archive.'
    download "$base/couchcoop-$version.SHA256SUMS" "$stage/SHA256SUMS" || fail 'Could not download release checksums.'
    expected=$(awk -v name="$archive" 'NF == 2 && $2 == name { print $1 }' "$stage/SHA256SUMS")
    [ "${#expected}" -eq 64 ] && printf '%s\n' "$expected" | grep -Eq '^[0-9a-fA-F]+$' || fail 'Missing or invalid checksum line.'
    if command -v sha256sum >/dev/null 2>&1; then
        actual=$(sha256sum "$stage/$archive" | cut -d ' ' -f 1)
    elif command -v shasum >/dev/null 2>&1; then
        actual=$(shasum -a 256 "$stage/$archive" | cut -d ' ' -f 1)
    elif command -v openssl >/dev/null 2>&1; then
        actual=$(openssl dgst -sha256 "$stage/$archive" | sed 's/.*= *//')
    else
        fail 'Install sha256sum, shasum or openssl first.'
    fi
    [ "$(printf '%s' "$expected" | tr A-F a-f)" = "$actual" ] || fail 'Checksum mismatch; the existing install was left alone.'
    check_running

    # Inspect names before extraction, rejecting extra roots and path traversal.
    if command -v unzip >/dev/null 2>&1; then
        unzip -Z1 "$stage/$archive" > "$stage/entries"
        extract() { unzip -q "$stage/$archive" -d "$stage/unpacked"; }
    elif command -v bsdtar >/dev/null 2>&1; then
        bsdtar -tf "$stage/$archive" > "$stage/entries"
        extract() { bsdtar -xf "$stage/$archive" -C "$stage/unpacked"; }
    elif command -v python3 >/dev/null 2>&1; then
        python3 -c 'import sys,zipfile; print("\n".join(zipfile.ZipFile(sys.argv[1]).namelist()))' "$stage/$archive" > "$stage/entries"
        extract() { python3 -m zipfile -e "$stage/$archive" "$stage/unpacked"; }
    else
        fail 'Install unzip, bsdtar or python3 first.'
    fi
    [ -s "$stage/entries" ] || fail 'The release archive is empty.'
    while IFS= read -r entry; do
        case $entry in couchcoop/*) ;; *) fail 'The archive must have a single couchcoop/ root.' ;; esac
        case /$entry in */../*|*/./*|*\\*) fail 'Unsafe path in release archive.' ;; esac
    done < "$stage/entries"
    mkdir "$stage/unpacked"
    extract
    [ -z "$(find "$stage/unpacked" -type l -print)" ] || fail 'Symlinks are not allowed in the release archive.'
    manifest=$stage/unpacked/couchcoop/couchcoop.json
    [ -f "$manifest" ] || fail 'The archive is missing couchcoop/couchcoop.json.'
    installed_version=$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$manifest")
    [ "$installed_version" = "${version#v}" ] || fail 'The manifest version does not match the release tag.'
    check_running
    if [ -e "$target" ]; then
        backup=$mods/.couchcoop-old-${stage##*-}
        [ ! -e "$backup" ] || fail 'Backup path already exists; try again.'
        mv "$target" "$backup"
        old=$backup
    fi
    mv "$stage/unpacked/couchcoop" "$target"
    # The new copy is committed; backup cleanup must never roll it back.
    if [ -n "$old" ]; then
        backup=$old
        old=''
        if ! rm -rf "$backup"; then
            printf 'CouchCoop: warning: could not remove old copy at %s; remove it manually.\n' "$backup" >&2
        fi
    fi
    if command -v xattr >/dev/null 2>&1; then xattr -dr com.apple.quarantine "$target" 2>/dev/null || :; fi
    printf 'Installed CouchCoop %s at %s\n' "$installed_version" "$target"
    printf '%s\n' 'If you are also subscribed on the Steam Workshop, the game loads whichever copy has the higher version (this one on a tie). Leave both enabled in the mod list.'
}
main "$@"
