# Install CouchCoop

Install the mod on the computer running Slay the Spire 2. Everyone else joins from a browser.
One download covers both the normal game and its `public-beta` branch on Steam.

You can [subscribe on the Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3799476240),
or install directly from [GitHub Releases](https://github.com/tfoxy/sts2-couch-coop/releases/latest).
The scripts below install the latest release and also work for updates.

## One-command install or update

Close the game first. You can read the [PowerShell script](../scripts/install/install.ps1) or
[shell script](../scripts/install/install.sh) before running it.

### Windows

Open PowerShell and paste:

```powershell
irm https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.ps1 | iex
```

Windows PowerShell 5.1 and PowerShell 7 are supported.

### Linux, Steam Deck and macOS

Open a terminal (Konsole in Steam Deck Desktop Mode) and paste:

```sh
curl -fsSL https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.sh | sh
```

The script needs `curl` or `wget`, a SHA-256 tool (`sha256sum`, `shasum` or `openssl`), and an archive
extractor (`unzip`, `bsdtar` or `python3`). If you use `wget` instead of `curl`:

```sh
wget -qO- https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.sh | sh
```

### What the script does

1. Finds the game through Steam's library list, including extra libraries and Flatpak Steam installs.
2. Finds the game's `mods` folder and creates it if needed. On macOS it uses `Contents/MacOS/mods` inside
   the game app. It refuses to change a symlinked `mods` or `mods/couchcoop` folder used by developer setups.
3. Resolves the latest GitHub release, or uses the version you requested.
4. Downloads the release zip and its `SHA256SUMS` file into a new hidden temporary folder inside `mods`.
5. Checks the archive's SHA-256 checksum. A mismatch stops the install and leaves your existing copy alone.
6. Refuses to continue while the game is running from that install folder.
7. Extracts and checks the release, then replaces `mods/couchcoop`. Replacing the whole folder removes
   old files that could interfere with updates. If the move fails, it restores the previous copy.
8. Removes its temporary files and prints the installed version and path. On macOS it also tries to
   remove the downloaded files' quarantine flag.

Start the game and leave CouchCoop enabled in the mod list.

## Choose a version or game folder

Replace `v0.7.2` with the release tag you want. Windows:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.ps1))) -Version v0.7.2
```

Linux, Steam Deck or macOS:

```sh
curl -fsSL https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.sh | sh -s -- --version v0.7.2
```

If the script cannot find your game, select its install folder explicitly. Windows:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.ps1))) -GamePath 'D:\SteamLibrary\steamapps\common\Slay the Spire 2'
```

Linux, Steam Deck or macOS (replace the example path):

```sh
curl -fsSL https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.sh | sh -s -- --game-path '/path/to/Slay the Spire 2'
```

You can combine the version and game-path options. A downloaded script also accepts `--help` in the
shell or `-Help` in PowerShell.

## Manual install

1. Close the game. Download `couchcoop-<tag>.zip` and `couchcoop-<tag>.SHA256SUMS` from
   [GitHub Releases](https://github.com/tfoxy/sts2-couch-coop/releases/latest), where `<tag>` is a release
   tag such as `v0.7.2`. Compare the zip's SHA-256 hash with the line in `SHA256SUMS`.
2. To verify the archive's GitHub build attestation with the [GitHub CLI](https://cli.github.com/), run
   this command, replacing the example tag with the one you downloaded:

   ```sh
   gh attestation verify couchcoop-v0.7.2.zip -R tfoxy/sts2-couch-coop
   ```

3. In Steam, right-click **Slay the Spire 2** → **Manage** → **Browse local files**.
4. Open the `mods` folder, or create it. On macOS, right-click the game app → **Show Package Contents**
   → `Contents/MacOS`, then open or create `mods` there.
5. If updating, remove the old `mods/couchcoop` folder first. Extract the zip into `mods` so you get
   `mods/couchcoop/couchcoop.json`, with the DLLs and other release files beside it. Avoid an extra
   nested `couchcoop` folder.
6. Start the game and enable CouchCoop in the mod list.

## Uninstall or return to Workshop-only

Close the game. Windows:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.ps1))) -Uninstall
```

Linux, Steam Deck or macOS:

```sh
curl -fsSL https://raw.githubusercontent.com/tfoxy/sts2-couch-coop/main/scripts/install/install.sh | sh -s -- --uninstall
```

Add `-GamePath` or `--game-path` if needed. Uninstall removes only `mods/couchcoop`; you can also delete
that folder yourself. It leaves your Workshop subscription and other mods alone.

## If you also subscribe on the Workshop

When CouchCoop is installed both locally and through the Workshop, the game loads whichever copy has
the higher version. On a tie, or if a version cannot be parsed, it loads the local copy.

Leave both copies enabled in the mod list. Unticking either can leave both disabled on the next launch.
To return to Workshop-only, uninstall the local copy using the command above, keeping your subscription.
