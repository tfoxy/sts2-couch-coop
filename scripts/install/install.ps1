# Install a GitHub release into a local Slay the Spire 2 install (PowerShell 5.1+).
# Test-only overrides: COUCHCOOP_INSTALL_WEB_BASE, COUCHCOOP_INSTALL_API_BASE,
# COUCHCOOP_INSTALL_STEAM_ROOTS (OS path separator; replaces roots and skips registry).
# Keep execution at the end: an incomplete download must not start an install.

[CmdletBinding()]
param(
    [string] $GamePath,
    [string] $Version,
    [switch] $Uninstall,
    [Alias('h')][switch] $Help
)

function Install-CouchCoop {
    param(
        [string] $GamePath,
        [string] $Version,
        [switch] $Uninstall,
        [Alias('h')][switch] $Help
    )
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'
    $stage = $null
    $old = $null
    $target = $null
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        if ($Help) {
            Write-Output 'Usage: install.ps1 [-GamePath DIR] [-Version vX.Y.Z] [-Uninstall] [-Help]'
            Write-Output 'Close the game before installing, updating or uninstalling.'
            return
        }
        $web = 'https://github.com'
        $api = 'https://api.github.com'
        if ($env:COUCHCOOP_INSTALL_WEB_BASE) { $web = $env:COUCHCOOP_INSTALL_WEB_BASE.TrimEnd('/') }
        if ($env:COUCHCOOP_INSTALL_API_BASE) { $api = $env:COUCHCOOP_INSTALL_API_BASE.TrimEnd('/') }
        $repo = 'tfoxy/sts2-couch-coop'

        function Test-GameInstall([string] $Path) {
            if (!$Path -or !(Test-Path -LiteralPath $Path -PathType Container)) { return $false }
            foreach ($file in @('release_info.json', 'SlayTheSpire2.exe', 'SlayTheSpire2')) {
                if (Test-Path -LiteralPath (Join-Path $Path $file) -PathType Leaf) { return $true }
            }
            foreach ($bundle in @(Get-ChildItem -LiteralPath $Path -Directory -Filter '*.app')) {
                if (Test-Path -LiteralPath (Join-Path $bundle.FullName 'Contents/MacOS/SlayTheSpire2') -PathType Leaf) { return $true }
            }
            return $false
        }
        function Assert-NotSymlink([string] $Path) {
            $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
            if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'mods or mods/couchcoop is a symlink (developer setup); refusing to change it.'
            }
        }
        function Assert-GameStopped {
            $prefix = $GamePath.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
            foreach ($process in @(Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue)) {
                if ($process.Path -and $process.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'The game is running from this install. Close it first.'
                }
            }
        }
        function Get-LatestRedirect {
            # Inspect the first redirect rather than fetching the release's HTML page.
            $request = [Net.HttpWebRequest]::Create("$web/$repo/releases/latest")
            $request.Method = 'HEAD'
            $request.AllowAutoRedirect = $false
            $request.Timeout = 30000
            $response = $null
            try {
                $response = $request.GetResponse()
                $location = $response.Headers['Location']
                if ($location -match '/releases/tag/(v[0-9]+\.[0-9]+\.[0-9]+)$') { return $Matches[1] }
                throw 'The latest release redirect did not contain a valid tag.'
            } finally {
                if ($response) { $response.Close() }
            }
        }

        if (!$GamePath) {
            $roots = @()
            if (Test-Path Env:COUCHCOOP_INSTALL_STEAM_ROOTS) {
                $roots = @($env:COUCHCOOP_INSTALL_STEAM_ROOTS.Split([IO.Path]::PathSeparator) | Where-Object { $_ })
            } elseif ([Environment]::OSVersion.Platform -eq 'Win32NT') {
                $steam = Get-ItemProperty -LiteralPath 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue
                if ($steam.SteamPath) { $roots += $steam.SteamPath }
                foreach ($programFiles in @(${env:ProgramFiles(x86)}, $env:ProgramFiles)) {
                    if ($programFiles) { $roots += Join-Path $programFiles 'Steam' }
                }
            } elseif ($IsMacOS) {
                $roots += Join-Path $HOME 'Library/Application Support/Steam'
            } else {
                # Steam keeps two links under ~/.steam/ to wherever it is installed, so both are searched.
                $relatives = @('.local/share/Steam')
                foreach ($alias in @('root', 'steam')) { $relatives += ".steam/$alias" }
                $relatives += '.var/app/com.valvesoftware.Steam/.local/share/Steam'
                foreach ($relative in $relatives) {
                    $roots += Join-Path $HOME $relative
                }
            }
            foreach ($root in $roots) {
                if (![IO.Directory]::Exists($root)) { continue }
                $libraries = @($root)
                $vdf = Join-Path $root 'steamapps/libraryfolders.vdf'
                if (Test-Path -LiteralPath $vdf -PathType Leaf) {
                    foreach ($match in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '(?m)^\s*"path"\s+"([^"]+)"')) {
                        $libraries += $match.Groups[1].Value.Replace('\\', '\')
                    }
                }
                foreach ($library in $libraries) {
                    if (![IO.Directory]::Exists($library)) { continue }
                    $acf = Join-Path $library 'steamapps/appmanifest_2868840.acf'
                    if (!(Test-Path -LiteralPath $acf -PathType Leaf)) { continue }
                    if ((Get-Content -LiteralPath $acf -Raw) -match '(?m)^\s*"installdir"\s+"([^"]+)"') {
                        $candidate = Join-Path (Join-Path $library 'steamapps/common') $Matches[1].Replace('\\', '\')
                        if (Test-GameInstall $candidate) { $GamePath = $candidate; break }
                    }
                }
                if ($GamePath) { break }
            }
        }
        if (!(Test-GameInstall $GamePath)) { throw 'Game not found. Use -GamePath DIR to select its install folder.' }
        $GamePath = (Get-Item -LiteralPath $GamePath).FullName
        $mods = Join-Path $GamePath 'mods'
        foreach ($bundle in @(Get-ChildItem -LiteralPath $GamePath -Directory -Filter '*.app' | Sort-Object Name)) {
            $macOS = Join-Path $bundle.FullName 'Contents/MacOS'
            if (Test-Path -LiteralPath $macOS -PathType Container) { $mods = Join-Path $macOS 'mods'; break }
        }
        $target = Join-Path $mods 'couchcoop'
        Assert-NotSymlink $mods
        Assert-NotSymlink $target
        if ($Uninstall) {
            Assert-GameStopped
            if (Test-Path -LiteralPath $target) {
                Remove-Item -LiteralPath $target -Recurse -Force
                Write-Output "Uninstalled CouchCoop from $target"
            } else {
                Write-Output "CouchCoop is not installed at $target"
            }
            return
        }

        [IO.Directory]::CreateDirectory($mods) | Out-Null
        $stage = Join-Path $mods ('.couchcoop-install-' + [guid]::NewGuid().ToString('N'))
        [IO.Directory]::CreateDirectory($stage) | Out-Null
        if (!$Version) {
            try {
                $release = Invoke-RestMethod -Uri "$api/repos/$repo/releases/latest" -UseBasicParsing -TimeoutSec 60
                $Version = $release.tag_name
            } catch {
                $Version = Get-LatestRedirect
            }
        }
        if ($Version -cnotmatch '^v[0-9]+\.[0-9]+\.[0-9]+$') { throw 'Could not resolve a valid release tag (expected vX.Y.Z).' }
        $archive = "couchcoop-$Version.zip"
        $zip = Join-Path $stage $archive
        $sums = Join-Path $stage 'SHA256SUMS'
        $base = "$web/$repo/releases/download/$Version"
        Invoke-WebRequest -Uri "$base/$archive" -OutFile $zip -UseBasicParsing -TimeoutSec 600
        Invoke-WebRequest -Uri "$base/couchcoop-$Version.SHA256SUMS" -OutFile $sums -UseBasicParsing -TimeoutSec 60
        $expected = @()
        foreach ($line in Get-Content -LiteralPath $sums) {
            if ($line -match ('^([0-9a-fA-F]{64})\s+' + [regex]::Escape($archive) + '$')) { $expected += $Matches[1] }
        }
        if ($expected.Count -ne 1) { throw 'Missing or invalid checksum line.' }
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected[0]) {
            throw 'Checksum mismatch; the existing install was left alone.'
        }
        Assert-GameStopped

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $reader = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            if ($reader.Entries.Count -eq 0) { throw 'The release archive is empty.' }
            foreach ($entry in $reader.Entries) {
                if (!$entry.FullName.StartsWith('couchcoop/', [StringComparison]::Ordinal)) {
                    throw 'The archive must have a single couchcoop/ root.'
                }
                if ($entry.FullName -match '(^|/)\.\.?(/|$)|\\') { throw 'Unsafe path in release archive.' }
                if ((($entry.ExternalAttributes -shr 16) -band 61440) -eq 40960) { throw 'Symlinks are not allowed in the release archive.' }
            }
        } finally {
            $reader.Dispose()
        }
        $unpacked = Join-Path $stage 'unpacked'
        Expand-Archive -LiteralPath $zip -DestinationPath $unpacked
        $new = Join-Path $unpacked 'couchcoop'
        $manifest = Join-Path $new 'couchcoop.json'
        if (!(Test-Path -LiteralPath $manifest -PathType Leaf)) { throw 'The archive is missing couchcoop/couchcoop.json.' }
        $installedVersion = (Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json).version
        if ($installedVersion -cne $Version.Substring(1)) { throw 'The manifest version does not match the release tag.' }
        Assert-GameStopped
        if (Test-Path -LiteralPath $target) {
            $backup = Join-Path $mods ('.couchcoop-old-' + [guid]::NewGuid().ToString('N'))
            Move-Item -LiteralPath $target -Destination $backup
            $old = $backup
        }
        Move-Item -LiteralPath $new -Destination $target
        # The new copy is committed; backup cleanup must never roll it back.
        if ($old) {
            $backup = $old
            $old = $null
            try {
                Remove-Item -LiteralPath $backup -Recurse -Force
            } catch {
                Write-Warning -Message "CouchCoop: could not remove old copy at $backup; remove it manually." -WarningAction Continue
            }
        }
        if (Get-Command xattr -ErrorAction SilentlyContinue) {
            try { & xattr -dr com.apple.quarantine $target 2>$null } catch { }
        }
        Write-Output "Installed CouchCoop $installedVersion at $target"
        Write-Output 'If you are also subscribed on the Steam Workshop, the game loads whichever copy has the higher version (this one on a tie). Leave both enabled in the mod list.'
    } catch {
        # Return instead of exit: this script can run in the player's interactive shell.
        Write-Error -Message "CouchCoop: $($_.Exception.Message)" -ErrorAction Continue
        return
    } finally {
        if ($old -and (Test-Path -LiteralPath $old)) {
            try {
                if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
                Move-Item -LiteralPath $old -Destination $target
            } catch {
                Write-Error -Message "CouchCoop: restore failed; previous copy is at $old" -ErrorAction Continue
            }
        }
        if ($stage -and (Test-Path -LiteralPath $stage)) { Remove-Item -LiteralPath $stage -Recurse -Force }
    }
}
Install-CouchCoop @PSBoundParameters
