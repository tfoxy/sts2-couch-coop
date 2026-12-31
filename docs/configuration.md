# Configuration

CouchCoop is a local STS2 mod that serves two browser clients. Machine-specific paths and generated artifacts stay outside version control.

## Hosted browser pages

Open the game address or scan its QR code to choose a player. The page at `/` is Couch Client.
It connects back to the same address and port. A saved link like `/?name=Alex` fills in the
name and still lets you choose. An older link with an empty name or a `seat` value also opens
the picker. The new page ignores old options such as `lang`, `renderer`, `stage`, `quality`,
`gamepad`, `staticBg`, `raiseHand`, `sw` and `iosInstall`. The Website still handles its own
`h`, `f` and `tunnel` parameters.

For the deprecated client, choose **Open the older page** in settings or open `/legacy/` at
the same address. The link on that page returns to `/`. The older page can use the original
mirror renderer alongside a session client watching the same player. The host serves no
separate install manifest or service worker for the older page. Over HTTPS, opening `/`
replaces the old service worker and clears its CouchCoop caches. The new worker keeps the
offline page and fetches the current app from the host on each visit.

The [Website bootstrap](local-network-access.md) still opens the older client. It has its own
install manifest and worker. Set `COUCHCOOP_LEGACY_PAGE=0` before starting the host to turn off
the older page, its Website bootstrap route and browser access to `/ws`. This also removes
the link from the new client. The host's internal connection to each player stays available.
Leave the switch at its default if anyone uses the Website bootstrap.

## Local STS2 Setup

Local contributors must create `sts2.local.yaml` at the repo root. Local builds must read STS2/Godot assemblies from this file:

```yaml
game:
  path: /absolute/path/to/SlayTheSpire2
  assembliesDir: /absolute/path/to/SlayTheSpire2/data_sts2_linux
```

`game.path` identifies the local game install for developer tooling. `game.assembliesDir` is required and is the only source for compile-time STS2/Godot assembly resolution. Build bootstrap may pass it to MSBuild as `Sts2AssembliesDir` or generate ignored props under `.sts2/`, but it must not infer assemblies from `game.path`.

Local developer builds default to `game.modsDir/couchcoop` when `game.modsDir` is set, otherwise `game.path/mods/couchcoop`.

`scripts/build-local-mod.sh --output <dir>` stages both pages in the chosen mod directory.
The hosted client goes in `frontend/` and the older page goes in `frontend-legacy/`.
Prepare a godot-couch-client checkout with the dependencies in its
[hosted web build instructions](https://github.com/tfoxy/godot-couch-client/blob/main/docs/hosted-web.md).
The local build requires that checkout even when skipping the native client pack.
Use `COUCHCOOP_FRONTEND_OUT_DIR=<dir>` for a standalone build of the older page or
`-p:CouchCoopBuildToLocalMods=false -o <dir>` for a standalone C# build.

Ordinary mod builds and release publishes compile the WebAssembly predictor from `client-guest/` and embed it in
`CouchCoop.Mod.dll`. The build needs Bash (Git Bash on Windows) and LLVM Clang with the WebAssembly linker
`wasm-ld`. Set `CLANG` to a compiler that can find that linker, install Android NDK `27.2.12479018` under
`ANDROID_SDK_ROOT` or `ANDROID_HOME` (on Linux, `~/.local/android-sdk` also works), or put `clang` and `wasm-ld`
on `PATH`. It also needs `wasm-opt` 123 (Binaryen), as every WebAssembly build here does: with mise it is
installed on first use, otherwise put it on `PATH` or set `WASM_OPT`. Use `-p:CouchClientPredictor=false` to build without the predictor or its toolchain.
For the local build wrapper, run `CouchClientPredictor=false scripts/build-local-mod.sh`.

`scripts/build-local-mod.sh` also builds what "Use new renderer (Beta)" needs, from the sibling godot-scenewire checkout: the browser client's wasm core, the streaming seat's capture extension and its WebTransport net module. Each is rebuilt only when its sources changed (`scripts/build-render-stream.sh`; a first build takes about two minutes and needs cargo, wasm-bindgen 0.2.129, wasm-opt 123 and cmake, a fresh one about 0.1 s), and the capture is deployed as `render-capture/` beside the assemblies, as a release lays it out. Set `COUCHCOOP_SKIP_RENDER_STREAM=1` to skip that step; the deploy then has no new renderer, and its settings panel says so.

Keep `spirectl`, `godot-scenewire` and `godot-scene-web` beside your CouchCoop checkout. A snapshot build also needs `godot-couch-client` and `sts2-better-touch`, found beside the main checkout from a linked worktree too; `COUCHCOOP_COUCH_CLIENT_ROOT` and `CouchCoopBetterTouchRoot` select other checkouts. A development build takes its copy of the touch mod from `CouchCoopBetterTouchRoot` (default `../sts2-better-touch`) and carries none without it. `COUCHCOOP_SCENEWIRE_ROOT` selects the stream sources and defaults to `../godot-scenewire`. `COUCHCOOP_SCENE_WEB_ROOT` selects the scene sources and defaults to `../godot-scene-web`. `COUCHCOOP_SPIRECTL_ROOT` selects the spirectl presentation sources the dev server aliases and defaults to `../spirectl`. Frontend typechecking resolves these sibling paths from `frontend/tsconfig.json`.

The mod also compiles the shared host library's C# declarations from a godot-couch-client checkout that has `host/`: `COUCHCOOP_COUCH_CLIENT_ROOT`, or `../godot-couch-client`. `scripts/build-local-mod.sh` builds the library itself when its sources changed (cargo, with its crates already fetched) and deploys it as `couch-host/<system>/` in the mod folder. It also packs that checkout's host dialog, with `host/scripts/build-ui.py`, as `couch-host/couch_host_ui.pck` ([Host dialog](#host-dialog)). The mod reads this PC's addresses through it and answers LAN discovery probes with it; its reply adds the host's identifier `id`, kept in `couch-host.json` in the mod's folder in the game's user data. When the library is missing, does not load or has another interface version, the mod logs the reason once (`host-library off reason=…`). Automatic discovery is unavailable, and **Connections** explains why. Players can still join by QR code using a private IPv4 address of this PC. Addresses on adapters with an IPv4 gateway are offered first.

LAN discovery replies use the highest-ranked current IPv4 address when the browser listener binds to all
interfaces. The initial reading is made at listener startup, then refreshed on demand off the game thread.
Readings are reused for two seconds, including when there is no address (the reply uses `127.0.0.1`). The ranked
candidates are logged at startup and whenever the chosen address changes. A pinned `COUCHCOOP_ADVERTISED_HOST`
or a listener bound to a specific address uses that fixed address throughout.

Release builds clone the five commits in `release-dependencies.json`. Local snapshot builds use the current commit of each clean sibling checkout and honor `COUCHCOOP_SCENEWIRE_ROOT`, `COUCHCOOP_COUCH_CLIENT_ROOT` and `CouchCoopBetterTouchRoot` when selecting one. `build-info.txt` records the five revisions and the JavaScript lockfile hashes.

Capture records in `eng/render-capture/<os>/` are per game executable. A new game version needs a new record only when the executable's GNU build-id (Linux) or PE identity (Windows: image size, timestamp and CodeView ID) changes. On Linux, run `readelf -n <exe> | grep 'Build ID'` and compare its first eight hex digits with the `id8` suffix in the record names. Records stage as extensionless `calibration.<engineId>` files. The `abi-table.<godot version>-audio-driver` table is staged beside them and passed as `GRC_AUDIO_ABI_TABLE` only to audio-granted streaming seats. When no record matches the running executable, the seat falls back to the Godot ABI table staged beside them (`abi-table.<godot version>-rendering-server`, from Scenewire): the capture derives the calibration from the running game itself, runs the same safety checks as with a record, and refuses to stream if anything disagrees. The seat log then says `calibration=derived`. To collect `derived-calibration.json` as the starting point for a committed record, install a development build using `scripts/build-local-mod.sh`. The capture writes the file into the seat's evidence directory (`couch-coop/render-stream/slot-N` under the host's game user directory).

On macOS, a capture record must match the running architecture's platform (`macos-arm64` or `macos-x86_64`), Mach-O `LC_UUID` and SHA-256 of the entire slice, including its code signature. Re-signing can change the hash while preserving the UUID. If no packaged record matches, the capture uses the staged rendering server ABI table when available. An explicitly configured record must match or capture is refused.

macOS records are per slice and named `megadot-<ver>-m<N>-<id8>.json`, where `id8` is the first eight lowercase hex digits of that slice's `LC_UUID` in byte order. The capture and net modules use `.dylib` files. Releases stage the universal, ad-hoc-signed capture and net dylibs under `render-capture/macos/`, beside their descriptor, any per-slice calibration records and the ABI tables. Linux snapshot packaging includes this directory when `COUCHCOOP_MACOS_CAPTURE_DIR` names a prebuilt macOS bundle containing both dylibs, `render_stream_capture.gdextension` and `build-info.txt`, plus the host library `libcouch_host.dylib` and `couch_host-THIRD_PARTY_LICENSES.txt`; without it snapshots print a notice and omit the directory, while releases require it. A `library-validation` refusal means the game's hardened-runtime signing policy blocks the capture library; the new renderer stays unavailable on that computer, and players can keep using the existing renderer.

When Scenewire adds hook slots, refresh the existing engine record with its current calibrator;
the executable still uses the same record name. Run
`scripts/calibrate-capture.sh --platform linux --exe <exe> --header <rendering_server.h> --refresh`
(use `--platform windows` for a PE executable).
This calibrates and verifies offline, requires an unchanged executable identity, preserves
`gameBuildsSeen`, and updates the record hash and calibrator provenance while retaining the prior
calibrator in `mergedSources`. Without `--refresh`, differing record bytes are refused. For a new
executable, omit `--refresh` and supply `--game-build <version>` and optionally `--steam-build <id>`.
Verify the result with `scripts/check-render-capture-records.sh --exe <engineId>=<exe> --header <rendering_server.h>`;
repeat `--exe` to check multiple executables together.

Windows calibration also derives and verifies `canvas_texture_storage`, recording `derived` in the
source JSON's `provenance.canvasTextureStorage`. If that derivation or verification refuses, calibration
keeps the verified main record without the field and records `refused` with the reason; capture then
refuses `platform-unrecorded` for that engine. Record checks validate the field's shape without a binary;
with `--exe`, they also require Scenewire's offline PE CanvasTexture verification to succeed.

A local deploy stamps its own identity into the output directory, and the deploy prints the version it wrote. `couchcoop.json` gets `9999.0.0+dev.<short sha>` (plus `.dirty` for an unclean tree), because a game that has this mod installed **both** from the Workshop and in `mods/` resolves the duplicate by version on the `public-beta` branch — a dev deploy that declared its release version would silently lose to a published item, and every seat the host spawns would load that item instead. Only the DEPLOYED manifest is stamped; `src/CouchCoop.Mod.Loader/couchcoop.json` is never written, and every other field, `affects_gameplay` included, is preserved verbatim. `build-info.txt` beside it records the source commit, branch, dirty flag, detected STS2 API lane and the sibling checkouts the deploy was built from (`scripts/stamp-local-mod.sh`, self-test `scripts/test-stamp-local-mod.sh`). It declares `couchcoop-local-build-info/v1`, so the release-archive gate keeps rejecting it as the release payload it is not.

`sts2 game deploy src/CouchCoop.Mod.Loader --build --restart --verify` uses the repo build script to stage artifacts and then lets `sts2` copy, restart, and verify through the configured local game.

C# browser server iteration is a local-development feature. Local builds set `CouchCoopEnableHotReload=true` and expose the spirectl v0 hot-reload shell from `couchcoop.dll`, while retaining CouchCoop's implementation contract at `1`. After one normal deploy/restart, edit `src/CouchCoop.Mod.HotReload/CouchCoopHotLogic.cs` or the linked browser server/protocol sources and run `sts2 --json dev mod-reload --project . --build --wait`. The hot-reload profile builds `CouchCoop.Mod.HotReload.dll` into `.sts2/hot-reload`, the shell shadow-loads it, swaps the active browser server generation, closes active browser sockets with `server-reload`, and refreshes existing lobby overlays in place. Shell, runtime host, listener, Harmony, Godot lifecycle, and headless process changes still require normal deploy/restart.

Published release archives set `CouchCoopEnableHotReload=false`. They contain the normal dynamic implementation loader but no hot-reload protocol, discovery methods, or `hot-reload/` payload; use a normal deploy/restart when changing a published installation.

To iterate on the older page and the host, run

```bash
npm --prefix frontend run dev
npm --prefix frontend run build:watch
sts2 --json dev mod-reload --project . --build --wait
```

The reloadable boundary is narrow: `sts2 dev mod-reload` swaps `CouchCoop.Mod.HotReload` only. Anything outside
that project — the browser listener, runtime/session state, the Godot lifecycle, the loader's protocol contract —
still needs the normal deploy/restart loop, and the loader reports a `reload_contract_version_mismatch` rather
than reloading across a contract change.

## Two game installs on one machine (game branches)

Testing against a beta or older game build needs a second install, and the whole difficulty is that
CouchCoop finds the game through two readers:

- the `sts2` CLI's config stack — `sts2.config.yaml` + `sts2.local.yaml` read from one directory,
  chosen by `SPIRECTL_CONFIG_DIR`, by `--config <file>`, or by walking up from the working directory;
- this repo's own reader — `Directory.Build.props` regex-reads `sts2.local.yaml` for
  `game.assembliesDir` / `game.modsDir` / `game.path` and honours `$(CouchCoopLocalConfigPath)`,
  `STS2_ASSEMBLIES_DIR`, `COUCHCOOP_GAME_MODS_DIR` and `COUCHCOOP_LOCAL_MOD_DIR`; plus
  `scripts/build-local-mod.sh`, which asks the CLI and falls back to its own sed reader.

`scripts/build-local-mod.sh` follows the CLI's resolved assemblies and config directory for both
compiles; an explicit `STS2_ASSEMBLIES_DIR` still wins. Before compiling or cleaning the output, it
compares the assemblies' game version with the target install's `release_info.json` (including an
explicit deploy destination). Different known versions refuse the build with exit 3 and a hint to
use the wrapper below. If either version is unavailable, it prints why the guard was skipped.

`scripts/with-game-branch.sh` is the one switch that feeds both resolvers, and the assertion that the
install you got is the install you asked for:

```bash
scripts/with-game-branch.sh list
scripts/with-game-branch.sh setup beta --game-path /path/to/the/second/install
scripts/with-game-branch.sh beta -- sts2 game deploy src/CouchCoop.Mod.Loader --build --restart --verify
```

A branch is a **config directory**, not a config file, because `SPIRECTL_CONFIG_DIR` moves the whole
stack there and every `sts2` call inside the wrapped command picks it up with no `--config` flag to
forget. `stable` (or `default`) is the repo root itself — today's behaviour, unchanged. Any other name
is `.sts2/branches/<name>/`, holding a real `sts2.local.yaml` with that install's paths plus symlinks
back to the repo root's `sts2.config.yaml`, `sts2.profiles.yaml`, `sts2.hooks.yaml` and
`sts2.hot-reload.yaml`. `.sts2` is gitignored, so a branch registry is local state only. An
unregistered name is an error naming the `setup` command to run — it never falls through to stable.

The wrapper exports `SPIRECTL_CONFIG_DIR`, `STS2_ASSEMBLIES_DIR`, `CouchCoopLocalConfigPath` (MSBuild
surfaces an environment variable as a property, so no `-p:` flag is needed), `COUCHCOOP_LOCAL_MOD_DIR`
and — for every branch except stable, and except a branch whose own `sts2.local.yaml` sets
`game.userDir` (see [Per-branch runtime state](#per-branch-runtime-state)) — `SPIRECTL_INSTANCE`.
An already-set `SPIRECTL_INSTANCE` wins,
and so does a scratch `COUCHCOOP_GAME_MODS_DIR`: `COUCHCOOP_LOCAL_MOD_DIR` outranks it in
`Directory.Build.props`, so deriving the mod output from the install would otherwise defeat the
scratch-directory valve every worktree build depends on.

### Why the second install cannot live in Steam's directory

Steam keeps exactly one install per appid per library folder, and switching a game's branch rewrites
that install **in place**. There is no arrangement where Steam holds both branches at once, so the
second install is a directory Steam does not manage — and it must be a **real copy, never a symlink
farm**. Godot resolves its own executable through `/proc/self/exe`, which follows symlinks, so a
symlinked `SlayTheSpire2` makes the game treat the *other* install's directory as its own and load
that install's `mods/`. The branch then runs a build you did not deploy to it, and nothing in the log
says so. `SlayTheSpire2.pck` may stay a symlink; the binary may not. The wrapper fails rather than run
when it finds a symlinked binary.

**`mods/` must never be shared between installs either.** `scripts/build-local-mod.sh` deletes the
stale top-level DLLs in the output directory and regenerates `hot-reload/`, `frontend/` and `frontend-legacy/` in place,
so one shared `mods/` means each deploy silently re-points the other branch at the build it just
made. The wrapper fails on a symlinked `mods/` too.

An install root also has to satisfy the CLI's own test: a `data_sts2_*` subdirectory holding **both
`sts2.dll` and `GodotSharp.dll`**. When it does not — a download still in progress looks exactly like
this — the CLI does not fail. It falls back to **Steam autodiscovery** and quietly resolves the stable
install instead, which is the same wrong-binary outcome arriving by a different route. The wrapper
compares the install the CLI resolved against the one the branch configures, refuses a `gamePath` the
CLI reports as `discovered`, and prints the build identity from `release_info.json` on stderr before
running, so the operator always sees which build they just drove. `setup` records that identity, and
the run form warns when it has drifted — that means the branch updated since registration.

### Per-branch runtime state

`SPIRECTL_INSTANCE` is the narrow knob: `sts2 --instance <name>` gives the game its own bridge socket
and passes its own `--user-dir`, so two branches never share save state. Do **not** reach for
`XDG_DATA_HOME` instead — it redirects far more than the game's user dir. `with-game-branch.sh` sets
`SPIRECTL_INSTANCE` to the branch name unless the environment already sets one, or the branch's own
`sts2.local.yaml` sets `game.userDir` directly under `game:` to a non-null value: an instance would
replace that profile with its own.

`instances.symlinkUserDataDirs: [couch-coop]` in the repo-root `sts2.local.yaml` symlinks the shared
`user://couch-coop` directory into each instance, and CouchCoop's caches live inside it. Sharing it
across branches is **safe**: the caches are version scoped at `couch-coop/cache/<version>/`, so a beta
instance and a stable one write to different directories even when the parent is shared. (It was not
always: the namespace used to carry only a schema number, and two branches sharing the directory served
each other bytes rendered by the other game build — a rendering bug with no visible cause. Scoping by
branch fixed that but left the *layout* depending on branch detection, which is why it is now the version.
See [Cache layout](#cache-layout).)

The **decompile corpus** is the other piece of per-branch state, and the one it costs most to get
wrong. `.sts2/toolchain` in this checkout is a symlink to `../../spirectl/.sts2/toolchain/` — a
corpus shared with the spirectl repo and built from the stable game — and `sts2 project recover
--kind decompile` rewrites `<toolchain.dir>/decompile/` wholesale. `toolchain.dir` defaults to a
*relative* `.sts2/toolchain` anchored on whichever directory the CLI chose, which under
`sts2 --config <file>` is the **working** directory. So a branch config that simply omits the key
sends a beta recovery straight into spirectl's stable corpus: 154 MB, twenty minutes to rebuild, and
nothing in the output names the game build that produced it, so the damage is invisible until
somebody reads beta sources believing they are stable. `setup` therefore writes an absolute
`toolchain.dir: <repo>/.sts2/toolchain-<branch>`, matching the `toolchain-public` /
`toolchain-public-beta` corpora already on disk, and the run form warns on every command when a
hand-written branch config omits the key or points it at the shared corpus. `stable` keeps
`.sts2/toolchain` — that corpus *is* the stable game's — and the banner labels it as such.

A branch's `sts2.local.yaml` also pins `project.profilesFile` and `project.hooksFile` at absolute
repo-root paths, which looks redundant next to the symlinks and is not. `sts2` resolves a profile's or
hook's relative command, its `cwd` and `${profileDir}` against the directory holding the
profiles/hooks *file* — the branch directory, if that file is reached through the symlink. The hooks
would load and then resolve `scripts/probe-…` to `.sts2/branches/<name>/scripts/probe-…`, which does
not exist. Naming the repo-root files outright puts that base directory back where the scripts are.

Nothing else from the repo-root `sts2.local.yaml` layers into a branch: the stack is exactly that
directory's `sts2.config.yaml` plus its `sts2.local.yaml`. Machine setup the root file carries —
`game.launchArgs`, `game.disableBackgroundThrottle`, `tools.gdrePath` — has to be copied into the
branch file by hand if the branch needs it. `setup` will not overwrite a hand-edited branch file
without `--force`, and `--force` rewrites it from scratch — every hand-added key is lost, so the
previous file is kept beside it as `sts2.local.yaml.replaced` and a replaced `toolchain.dir` is
called out by name.

Self-test for the wrapper itself: `scripts/test-with-game-branch.sh`, which builds synthetic installs
in a temp directory and needs no real game install.

### Building for a branch

**Release lanes cover Steam stable and beta.** The `public-beta` release lane serves Steam stable
v0.111.1 with a v0.111.0 floor; `beta-v113` keeps its v0.113.0 floor. The v107 release lane is retired,
and the merged payload requires v0.111.0 or newer. Lane names stay unchanged.

`with-game-branch.sh public-beta -- <any build>` selects a configured install: the API lane table in
[`../spirectl/bridge-mod/Sts2GameApi.props`](../../spirectl/bridge-mod/Sts2GameApi.props) maps
`v0.111.0` to lane `v111` and `v0.113.0` or newer (including `v0.114.0`) to `v113`.
The repo root's `Directory.Build.props` imports that same table so CouchCoop's own sources are
`#if`-split by game build exactly as the bridge's are, and the lane is
**detected from the install being compiled against**, or passed
explicitly when there is no install to detect from. Detection chooses the newest lane whose floor is
at or below the game version. A build outside the table's tested list warns and attempts that lane;
an unreadable version or a game below every floor still fails with a setup error.

Two consequences worth knowing before you build for a branch:

- The lane follows `Sts2AssembliesDir`, so anything that changes which install you compile against
  changes the lane with it. That is the whole reason `with-game-branch.sh` exists: `sts2 --config
  <file>` alone moves the CLI and leaves the MSBuild reader pointing at the other install, and the
  resulting binary is wrong in a way nothing downstream notices.
- A **release** build has no install to detect from, so it is told the lane instead. It compiles
  against a staged reference SDK — a bare assemblies directory with no `release_info.json` — and
  `scripts/package-release.sh` therefore passes `-p:Sts2GameApi=` from
  [`release_lane_game_api()`](../scripts/lib/release-lanes.sh). Adding a release lane is therefore a
  reviewed set of rows in [`scripts/lib/release-lanes.sh`](../scripts/lib/release-lanes.sh) — the lane
  name, its game API, the game build it is compiled against, its Steam branch, and its **game floor** —
  plus a pinned reference SDK under
  [`eng/Sts2.ReferenceSdk/<lane>/`](../eng/Sts2.ReferenceSdk/README.md) (project +
  `packages.lock.json`, both tracked). The current pins are `FuYnAloft.Sts2.References 0.111.0-beta`
  for `public-beta` (API `v111`) and `0.113.0-beta` for `beta-v113` (API `v113`). A lane with no row
  fails the release by name rather than publishing an undeclared one.

  The floor is the row that is easy to forget and impossible to omit. One release archive carries every
  lane under `lanes/<floor>/` and the mod picks one at load time, so the floor both **names** a lane's
  directory and **orders** it against the others; a lane without one cannot be placed in that order.
  The payload's own `min_game_version` is the lowest floor of the lanes it carries, which is what makes
  a single download refuse a game older than anything it supports while still loading on everything
  newer. See [commit-and-release.md](commit-and-release.md) for the packaging and publishing side.

### Verifying a new game build

At load time, a release payload also chooses the nearest lane floor at or below the running game.
A game above the highest shipped floor still loads that lane and logs
`loader-untested-game-version built=<floor> game=<version>`. A flat development build stamped for an
older game also loads with that warning; a newer or unparseable build stamp is refused.

Startup guards isolate failures by feature. A changed game member can disable the feature that
uses it while unrelated features, including the QR host button, can still start. The log names a
disabled feature with `[couchcoop] feature-disabled name=<feature> reason=<ExceptionType: message>`.
Optional host-panel setup and host-audio targets are guarded separately. Init ends with one line:

```text
[couchcoop] compat-summary game=<version> payload=<lane floor|flat> untested=<true|false> disabled=[<feature names>]
```

`untested` records whether the loader attempted an older payload; it is not a live gameplay test
result. Check `disabled` and the preceding diagnostics when a feature is missing after an update.

Some game members do not fail a build when they move. Harmony targets and reflective reads need a
metadata check against the new install, as do compiled calls whose signatures may have changed.
Rebuild against that install with deployment disabled, then run:

```bash
export CouchCoopBuildToLocalMods=false
dotnet run --project tests/CouchCoop.Mod.Tests -- beta-targets
sts2 --json code verify-references \
  "src/CouchCoop.Mod.Loader/bin/Debug/net9.0/couchcoop.dll,src/CouchCoop.Mod/bin/Debug/net9.0/CouchCoop.Mod.dll,src/CouchCoop.Mod/bin/Debug/net9.0/CouchCoop.Spirectl.dll" \
  --assemblies-dir "<new install>/data_sts2_linuxbsd_x86_64" \
  --control-assemblies-dir "<known-compatible install>/data_sts2_linuxbsd_x86_64"
```

The configured `game.assembliesDir` must point at the new install before rebuilding. The control
must resolve the built DLLs' references; a `control-dirty` result means the control inputs need
correcting. Always pass `--control-assemblies-dir`: it enables detection of reshaped signatures,
such as an added parameter, that a name-only lookup can miss.

The behavioural gate is `tests/scenarios/steam-host-join.sts2.yaml`. Run it separately in the live-QA
environment: a metadata check cannot see a protocol step that was *added*, so neither gate alone
establishes that a seat can join.

## Browser assets, audio and the cache

### Seat audio

The mirror's **Audio** setting starts off. When enabled, a seat viewer hears that seat's SFX, music,
ambience, loops and debug MP3 sounds at its own in-game volumes. In the host view, **Audio** plays the
host's own game at the host's in-game volumes. The host's `/ws?lane=audio` event lane accepts connections
while host browser access is allowed.
`COUCHCOOP_AUDIO=off` disables the audio reporters and private renderer for the session while keeping the
headless seat's existing FMOD mute and shutdown behavior. `COUCHCOOP_AUDIO_RENDER_WORKERS` selects one or two
private SFX take workers (default one).

The browser connects to the host's `/audio` render WebSocket. Seat viewers receive their audio events on the
relayed `/ws?seat=<route-id>&lane=audio` WebSocket. The seat route id is the opaque id the mirror connection already
uses; it is not the player's id or a seat port. SFX takes are served immutably under `/audio/take/…`, with a
ready-key index at `/audio/takes` and validated debug MP3 bytes under `/audio/tmpsfx/…`. SFX takes live in a
64 MiB memory LRU and, when quota permits, in the on-disk cache below. Music and ambience are streamed and never
written to disk.

### Asset routes

- `/res/{path}` serves a resource by its path relative to `res://` (never a scheme-prefixed key), as `raw` (the
  default) or with an explicit `?format=png`; an unknown format is a client error. A `::{sub-resource-id}` request
  is extracted from its parent's raw document and takes no `format`.
- `/spines/` serves `application/vnd.couchcoop.spine-clip` bodies (the `SPCL` wire format). The one supported
  escalation selector is `retry=1`.
- `/bg/{id}`, `/bg/events/{id}` and `/bg/rooms/{id}` serve static backgrounds; the codec is identified by
  `Content-Type`, not by a path extension, and a current URL is immutable.
- Every asset route also accepts `b={token}`, the host's game build. It is a **cache-busting qualifier, never a
  selector**: the host ignores it and a request with it is byte-identical to one without. Clients append the
  `assetCacheToken` from the `session` envelope to every asset URL they mint, so a game update re-addresses the
  assets instead of leaving one build's bytes cached under a URL the next build also asks for (asset answers are
  `Cache-Control: public, max-age=31536000, immutable`).

Consumers must not infer a representation from a filename or add their own resource aliases.

### Prerendering Spine clips

To populate the host's Spine clip cache before accepting browser play, pass `--prerender-spines` through the
normal game launch command, or set `COUCHCOOP_PRERENDER_SPINES=1` in the game's environment:

```bash
sts2 game launch -- --prerender-spines
```

CouchCoop starts the browser server first and discovers clips in the background. Progress and the final
`COUCHCOOP_SPINE_PRERENDER` JSON summary are written to `godot.log`; failures are per clip and do not stop
lazy rendering or the remaining warmup work.

### Cache layout

CouchCoop's asset caches are keyed by the installed game version. New-renderer texture variants are keyed by
their content and shared across installs that use the same cache base:

```
user://couch-coop/cache/
  <version>/                    one per game version ("v0.111.1", "v0.113.0"), at most two
    .cache-identity.json        the stamp: game version, content hash, cache versions
    assets/  geoclips/  astc/  pending/
  textures/                     shared new-renderer textures
  .trash/                       purged trees, deleted in the background
```

- The directory is named after the version in the install's own `release_info.json`, so two installs on different
  versions never share one, and switching branches back and forth keeps a directory per version.
- On startup the stamp is compared with the running install. If the game version, its content hash or a cache
  version moved, the directory is renamed aside before anything reads it and deleted in the background, so even a
  large cache costs no startup time.
- At most two version directories survive; the lowest version is retired first. Leftover branch-named directories
  from an older layout (`public/`, `public-beta/`) are reclaimed outright.
- An install that reports no usable game version skips the version cache and logs `cache disabled: this install reported no
  usable game version`. `release_info.json` is found by walking up from the mod assembly and then from the game
  executable, which is what makes a Steam Workshop install work.
- `COUCHCOOP_CACHE_ROOT` moves the whole cache.

The new renderer's browser seats default to ASTC textures, which supported devices can upload directly to the GPU.
The shared `textures/` cache stores ASTC variants and their opacity maps, with a 1 GiB budget and least recently
used eviction. The QR dialog can prepare these variants ahead of play. Preparation done with an earlier codec
must be run again. A new seat encodes textures only when the host has more logical processors than running game
instances, including the new seat. Otherwise it reuses cached variants and falls back to ordinary texture delivery
on a cache miss. Set
`COUCHCOOP_RENDER_STREAM_TEXTURES=passthrough` or `COUCHCOOP_RENDER_STREAM_TEXTURES=rgba` before launching the
host to switch delivery modes and bypass the shared texture cache, or use `astc` to select the default explicitly.
If the host cannot write to `textures/`, ASTC delivery remains available within the same processor budget and the
preparation button is hidden.

## Local network name (mDNS responder)

The in-game QR dialog offers `http://<machine>.local:<port>/` as an explicit, manually selectable option after
the literal-address and other link options. The mod publishes that name itself: a minimal RFC 6762 responder
joins `224.0.0.251:5353` on every usable IPv4 interface and answers A (and ANY)
queries for exactly one name — `Environment.MachineName` normalised by `QrHostOptions.ToMdnsHostName`, i.e.
byte-identical to the string the dialog renders. It answers with the address of the interface the query
arrived on, sends two announcements at startup and a goodbye (TTL 0) on shutdown, and publishes nothing else
(no service/PTR/SRV records, IPv4 only).

**A records only, deliberately.** An AAAA question is left unanswered even though clients ask for one: the
browser server binds `IPAddress.Any`, which is AF_INET, so an AAAA answer would name an address nothing is
listening on — and browsers prefer IPv6 when both resolve. Answering AAAA needs a dual-stack listener first.
Measured on an Android client, the phone asks A and AAAA as separate datagrams over the IPv4 group and
resolves fine from the A alone.

This used to be left to the operating system, which is fine on Linux (avahi) and macOS (Bonjour) but not on
Windows: a stock Windows install has no `.local` responder at all (it advertises over LLMNR/NetBIOS, which
phones do not speak, and Bonjour only arrives bundled with other software), and `Environment.MachineName` is
the NetBIOS name — uppercased and truncated to 15 characters — so even a machine that *does* run Bonjour can
publish a different name than the QR shows.

Where an OS responder is already running, both answer with the same address for the same name. RFC 6762 treats
identical rdata as legal coexistence, not a conflict, so avahi does not conflict-rename the host.

- Kill switch: `COUCHCOOP_MDNS_RESPONDER=0` (also `false`/`off`/`no`) disables the responder entirely. Unset
  means the platform default, which is to publish **except on macOS** — see the macOS section below; `=1` (or
  any other non-falsey value) publishes there too.
- Related: `COUCHCOOP_ADVERTISED_HOST` pins the advertised address outright and wins the QR dialog's default row.
- Startup logs one of `mdns-responder publishing name=… interfaces=…`, `mdns-responder-disabled`, or
  `mdns-responder-unavailable detail=…`. Any socket failure (port 5353 denied, no multicast route, hostile
  firewall) disables the responder only — the browser server and host UI are never affected.

### Is the name actually reaching the network? (self-check)

Binding the socket, joining the group and writing datagrams all succeed whether or not a firewall is silently
dropping inbound 5353, so the responder cannot tell "working" from "mute" by return codes. Two observations
can, and both are logged:

- **the startup self-check** — a few seconds after start the responder asks the multicast group for its own
  name from an ephemeral socket, over the real network, and reports whether its own address came back. An
  answer from a *different* machine for our name is counted as a failure, not a success: that is a name
  conflict, and defaulting the QR to it would send players to somebody else's box.
- **per-interface answered counts** — how many address queries this responder has actually served, by arrival
  interface. **Zero on every interface, on a host phones can otherwise reach, is the fingerprint of inbound
  UDP 5353 being dropped before it arrives.**

Both appear on one line:

```
[couchcoop] mdns-responder self-check selfCheck=Answered answered=3 byInterface=if2=3 name=living-room-pc.local
```

`selfCheck=Unanswered` **swaps the `.local` row's detail line for a "didn't answer" warning** and appends the
same warning to its hover tip. It moves nothing: the mDNS row is ALWAYS last in the dialog (it is the least
reliable method, so `QrHostOptions.Build` appends it after every address row regardless of the self-check), and
it is never disabled or removed — the name may still resolve for a phone on a segment the probe could not
reach, and a player who wants mDNS can still select it explicitly. The browser never switches to the `.local`
origin automatically; if the selected mDNS code does not work, choose a literal IP row instead.
`selfCheck=NotRun` never badges anything — `mdnsNameResolves` defaults to TRUE, because an unrun probe is not
evidence.

- Kill switch: `COUCHCOOP_MDNS_ROW_SELFCHECK=0` suppresses the "didn't answer" badge; it does not move the
  `.local` row or make it the default.

### Windows

Publishing the name does not open the firewall. If **Connections** identifies Windows Firewall as the
blocker, select that row and press **Allow through firewall**. Windows will ask you to allow
**Windows PowerShell** to make changes. Approving adds rules for the game and can disable existing blocks across
network types. See [Windows Firewall](security.md#windows-firewall) for the scope of those changes.

The check concerns the network profile (Domain, Private or Public) of the address offered to players.
If the configured address is unavailable, the library uses its first offered address. Without an
identifiable active network, the verdict is unknown. Once triggered, the check runs again when the
advertised host changes.

Set `COUCHCOOP_FIREWALL_PROBE=off` to disable the firewall check and hide the button. Without the shared
host library both the check and the button are unavailable.

For name resolution the host firewall must allow **inbound UDP 5353** for the game executable. Windows
blocks it by default on the Public profile, and a firewall prompt answered for the game's TCP listener
does not necessarily cover UDP. To allow just mDNS, run this from an elevated prompt.

```
netsh advfirewall firewall add rule name="STS2 Couch Co-op mDNS" dir=in action=allow protocol=UDP localport=5353 program="C:\Path\To\SlayTheSpire2.exe"
```

Also check the network profile itself: a LAN marked **Public** blocks far more than a **Private** one, and
couch co-op is by definition a private-network activity.

Two more Windows-specific traps worth knowing:

- **A Windows client connecting to a Windows host proves nothing about mDNS.** Windows resolves another
  Windows machine's name over LLMNR/NetBIOS, which phones do not speak — so host-and-client-both-Windows can
  work perfectly while every phone gets `ERR_NAME_NOT_RESOLVED`.
- **Another process may already own 5353 exclusively.** Bonjour (bundled with iTunes, Adobe products and
  others) and some Windows components bind it; if that binder did not allow port sharing our bind fails and
  logs `mdns-responder-unavailable detail=bind:…`, which is the line to look for.

If the `.local` row still fails on a phone, pick the literal IP row in the QR dialog's host selector — that
path only needs the app's TCP port, which is already working if the game is reachable at all.

To verify by hand on a machine with a working responder, run the responder standalone and query it with a raw
mDNS probe:

```bash
dotnet run --project tests/CouchCoop.Mod.Tests -- mdns-harness 30            # publish <machine>.local
dotnet run --project tests/CouchCoop.Mod.Tests -- mdns-harness 30 probe-name # publish probe-name.local
```

`dig @224.0.0.251 -p 5353 <name>.local A` is *not* a reliable check: dig discards a reply whose source address
differs from the address it queried, which is true of every mDNS legacy-unicast reply (they come from the
host's real IP). Use a raw UDP probe, `avahi-resolve -n <name>.local`, `getent ahostsv4 <name>.local`, or a
phone on the same LAN instead. Publishing a name no OS responder owns (the second form above) is the way to
prove the answer came from the mod rather than from avahi/Bonjour.

### macOS

**`.local` is the OS's job here, not ours, and on macOS we do not do it.** macOS runs Bonjour, which already
publishes and answers for the machine's own name — the responder above exists for Windows, which has nothing
equivalent (see the note under "Local network name"). So **the responder defaults to publishing nothing on
macOS**: it binds no socket, joins no group, announces nothing, and logs
`mdns-responder-disabled detail=macos-bonjour-owns-the-name`.

That is a safety decision as much as a tidiness one. The coexistence argument under "Local network name" holds
only while both responders answer identically, and it assumes we can never be wrong about the name. Bonjour is
the authoritative owner: it *probed* for the name (RFC 6762 §8.1) and it *defends* it (§9), and we do neither —
we would be writing A records with the cache-flush bit set for a name somebody else owns. Wherever our answer
set differed from Bonjour's (an interface Bonjour excludes, an address that moved between our 30-second
refreshes, a subnet we rank differently) that difference is a name conflict, and macOS resolves conflicts by
**renaming the computer**, visibly, for the user. The upside would have been nil, because Bonjour publishes the
name already.

- `COUCHCOOP_MDNS_RESPONDER=1` publishes anyway, if you need to compare behaviour.
- `COUCHCOOP_MDNS_RESPONDER=0` is still fully inert — no socket *and* no self-check.
- The startup line carries `mode=` (`Publishing` / `SelfCheckOnly` / `Off`), and
  `dotnet run --project tests/CouchCoop.Mod.Tests -- mdns-harness 30 "" selfcheck` runs just that mode by hand.

**The self-check still runs**, because the QR dialog's `.local` row asks whether the NAME resolves, not whether
we published it — and on a Mac the answer should be yes, via Bonjour. Which is the other thing to know here:
**on macOS neither self-check signal attributes the answer to us.** The responder does no duplicate-answer
suppression, so where it *is* publishing a phone's query is answered twice and `answered=` climbs normally; and
`selfCheck=Answered` only ever means *some* responder returned one of our own addresses, which Bonjour does.
Both readings are therefore about the NAME resolving, not about who published it. That is the right thing to
care about, but never read a green self-check on macOS as evidence that this responder did any work — by
default it did none. (Turning publishing off cannot make the row report failure by accident: with no verdict
recorded at all, `mdnsNameResolves` stays unset and `MdnsRowTrusted()` reads that as "assume it works".)

**What actually breaks a macOS host is inbound TCP to the browser server, and there are two separate gates for
it.** Both fail the same way: the host binds and listens, the QR encodes a correct address, the phone scans it
and then times out, and the host logs nothing — because `bind` succeeded and `accept` is simply never reached.

- **The Local Network privacy permission** — System Settings → Privacy & Security → Local Network. macOS
  prompts once per app, the first time it touches the local network. On a Steam-launched game that prompt is
  easy to lose: it can be attributed to **Steam** rather than to the game, it may have been answered (either
  way) long before CouchCoop was installed, and it can be drawn behind the fullscreen game window. Check that
  both Steam and Slay the Spire 2 are switched on in that list.
- **The application firewall** — System Settings → Network → Firewall → Options. When it is on, macOS asks
  once whether to accept incoming connections for the game and remembers the answer; "Block all incoming
  connections" overrides the per-app allowance entirely. The mod can open neither gate: the privacy permission
  is the user's to grant and the firewall needs admin — the same rule as Windows above.

Neither gate has anything to do with mDNS, so the fallback is not the usual one: a literal IP row does not
route around them. If a phone cannot reach the host at all, check these two before touching anything in this
section.

**The host now says something when this happens.** Ninety seconds after a host lobby appears, if the browser
listener has accepted no inbound TCP connection at all, the connections panel gains a warning-level **Host
service** row (`host-no-inbound-connections`) whose technical detail names both gates by their settings path.
The clock starts at the lobby, not at the bind — the listener is up from mod init, so a bind-anchored clock
would warn every player who never wanted co-op — and any accepted connection, on either the plain or the secure
listener, cancels the warning or withdraws a standing one.

Read the row for what it says and no more. From inside the host, **"nobody has scanned the code yet" and
"nothing can reach this port" are the same observation**: a blocked connection never reaches `accept`, so there
is nothing to distinguish them by, and the copy deliberately does not pick one. It is a prompt to check, not a
verdict. It will also appear on a host playing only with remote Steam friends over native clients, where no
browser is expected to connect at all.

- `COUCHCOOP_REACHABILITY_WARN_SECONDS` overrides the threshold. `0` (also `off`/`false`/`no`) disables the row;
  anything else is clamped to 15–3600 seconds. Garbage falls back to the default rather than disabling it.
- Startup logs `host-ui diagnostic code=host-no-inbound-connections detail=no-inbound-connection-in-90s` when it
  fires, and one line when a connection clears it.

**macOS profile isolation:** Godot has no macOS `--user-dir` or data-root variable, but it derives this game's
custom `user://` from `$HOME/Library/Application Support/SlayTheSpire2`. A seat therefore receives a per-slot
fake `$HOME`: ordinary home entries are symlinked back to the host, while `Library`, `Application Support`, and
`SlayTheSpire2` are real directories ending at the seat's isolated profile. The macOS CI job runs both the
game-free farm suite and stock Godot against that fake home. It does **not** prove a full STS2 session on a Mac.
Steam, FMOD, or a native dependency that calls `getpwuid` can still select a path outside `$HOME`.

If the farm cannot be prepared (for example, `HOME` is missing or a filesystem operation fails), the launcher
falls back to the shared host profile and raises the existing `host-seat-profile-shared` warning. That warning is
a real fallback, not the normal macOS path; the seat still receives an explicit per-slot log file so the host log
is not truncated.

## Streaming the new renderer over the LAN

Couch Client streams a player's game from their game instance to the browser. On the older page,
choose **Use new renderer (Beta)** to use streaming.
The stream and its rendering resources use the same host endpoint as the page's game connection: WebSocket
for HTTP hosts and secure WebSocket for HTTPS hosts. Viewing in a browser does not require exposing separate capture
ports or enabling UDP. The host forwards these requests through its private seat connection to a capture
listener on loopback. Explicit direct capture endpoints remain available for QA. Session clients
are offered [WebTransport](#webtransport-for-session-clients) by default, which does use UDP.
To enable that direct QA mode, set `COUCHCOOP_RENDER_STREAM_DIRECT=1` before launching the host; normal viewing
does not require it.

On phones and tablets, the older page’s stream renderer defaults to static shaders and particles and uses a still background
created on your device where supported. It also defaults to still character poses for games running without
a window, such as a browser player's own game. Desktop browsers start with animated effects and backgrounds
and leave character animations alone. Saved choices in Settings override these defaults. When a game is shown
on a TV or monitor, Freeze spines starts off. Turning it on also freezes character animations on that screen.

In session clients that support minor 1, **Still particles** in Performance holds CPU-computed particles on
the game instance serving your screen, so the stream sends less data. It starts on for games
running without a window (including browser player instances and headless hosts), and off for games with a
window. All devices sharing a screen share this setting. It takes effect during play and stays at the selected
value for the lifetime of that game process, even when its last viewer leaves. Both performance presets leave
the setting alone. GPU-computed particles still have their own device-side setting.

When Still particles is on, CPU particles are held for every viewer of that screen. When it is off and no
session client watches the screen, the old browser pages can still hold them by unanimously requesting static
particles. Older session clients do not offer the new setting.

The new renderer's **Compressed textures** setting uses compressed textures from the host when available to
save graphics memory. It starts on for phones and tablets and off for desktop browsers. Set
`COUCHCOOP_RENDER_STREAM_TEXTURES=passthrough` before launching the host to disable delivery of the extra
compressed variants. Building the render-stream client from source requires Emscripten 4.0.11. Set `EMSDK_DIR`
if the activated SDK is outside `~/.cache/godot-render-stream/emsdk`.

`COUCHCOOP_STREAM_AUDIO=gsw` opts older pages into the experimental GSW audio track; it is off for them by
default. The host grants a separate audio credential to viewers of the stream renderer.
[Session clients](#sound-for-session-clients) do not need it. `COUCHCOOP_AUDIO=off` takes precedence. Mirror viewers keep the existing audio lane. On the stream renderer,
the same Audio toggle opens GSW’s audio track with its separate credential and retains the existing gesture
and hidden-tab handling.
With `?audioDiag=1`, `window.__couchCoopStreamAudioDiag()` returns bounded stage events and sequence counters; each track open replaces the ring.
The stream viewer keeps a control-only `/ws?seat=<route-id>&lane=stream-audio` connection while audio
is enabled. The host opens `/internal/audio-link` through that seat's authenticated private pipe;
this route refuses browser origins and non-loopback clients. Only rendered PCM reaches the viewer.
The host module binds the game's already-loaded FMOD libraries and reads banks directly from the PCK;
no FMOD library or bank is sent to a browser. `scripts/build-render-capture.sh --fmod-only` builds the
optional module into the capture output directory without building or deploying the frontend.
Local builds with the flag enabled also stage the module beside the capture.

Windowed and headless hosts offer the new renderer when the packaged `render-capture/` or the operator's
`COUCHCOOP_RENDER_CAPTURE_EXTENSION` configuration resolves. Choose the host's view in Couch Client.
On the older page, also tick **Use new renderer (Beta)**.

A windowed host first loads its capture when you open the QR/join panel from the lobby or pause menu,
or when any browser connects for a seat or the host's view. It starts in lean tracking mode, remembering
resources for later streaming without per-frame capture work or background threads. Playing ordinary
multiplayer without using couch never loads the capture or installs its native hooks.
Windowed hosts set `GRC_CANVAS_TEXTURE_RESOLVE=1` to stream CanvasTextures created before capture loaded; the resolver fails closed on builds or renderers it cannot validate.

Choosing the new renderer on a host-view page attaches the capture and starts streaming. After the last
streaming viewer leaves or switches to the old renderer, a short grace period allows reconnection
before capture stops and detaches back to lean tracking. The next request attaches it again. The picture
letterboxes inside the player's window, which is never resized, and stopping the stream restores the
player's display settings. Hosts started with Godot `--headless` and streaming seats load their capture
in standby at startup and keep it attached.

The host's capture listens only on `127.0.0.1:13346`, supports up to four capture connections, and keeps
texture pixels available for the old renderer's `/res` routes. Development builds use the evidence directory
`couch-coop/render-stream/slot-0` under the host's game user directory. Release builds do not create
streaming seat or host evidence directories. If capture configuration or loading
fails, or capture cannot attach again, the host logs the reason and continues with the old renderer.

On the older page, players can switch renderers without restarting their game instance. During a switch, the browser
retains its last compatible scene with input disabled until the replacement is ready. Some animations
may continue on that retained scene. Each player has an independent capture lifetime;
the existing idle grace period allows a stream connection to reconnect without immediately discarding capture.

After updating from a build without shared-endpoint streaming, restart the host. A browser page left open from
the older build cannot use either renderer: when it asks for a renderer or sends input, the host tells it to
reload, and it reloads into the current client.
The Website bootstrap still follows the browser's mixed-content and Local Network Access rules described in
[local-network-access.md](local-network-access.md). Relaying does not bypass those rules.

See [security.md](security.md#new-renderer-over-the-lan) for authorization and transport boundaries.

### Choosing and rejoining a player

Session clients include the page at `/`, native apps and [dedicated web clients](#dedicated-https-client). Those that
support [player selection](architecture.md#session-routes-and-player-selection) can list the host
and local players in a multiplayer lobby or run. Remote players are omitted. The device count
includes both session clients and older pages. Turning off access to the host's
screen leaves other players' screens available.

Choose a player or use their name to share their screen. In a saved lobby, a matching name goes
to that player's saved place. You can enter a new name in a new game's lobby if there is room.
The main menu and single-player screens have no player list to choose from.

When the last device disconnects in the lobby, someone else can take the place immediately,
except during a [picture replacement](#shared-picture-size).
The host keeps the game process for 30 seconds to make a quick return faster. If the place still
belongs to the same player after that, reconnecting can start a fresh process. If someone
else took the place, the host looks up your name instead. You can get a new place in a lobby
with room. In a saved or started game, your name must match a player in that game.

If you pick an occupied place by hand, you share that player's screen even if your device
remembers another name. If the place has disappeared, the host uses your name.

### Shared picture size

Each player's screen, including the host's, has one picture for all its viewers. The height
stays at 1080 pixels. The narrowest requested width wins, regardless of who joined first.
For example, a 2:1 phone and a 21:9 monitor share a 2160×1080 picture. A viewer that reports
no shape or a drawing area narrower than 16:9, including portrait, counts as 1920×1080.

Set `COUCHCOOP_RENDER_STREAM_MAX_WIDTH` before launching the host to cap the width in pixels.
The default is 2520 (21:9). The host limits integer values to 1920–5400 and rounds odd values
down to an even number. An unset or invalid value uses the default. Set it to 1920 to keep
every stream at 16:9.

The older page contributes its requested width when using the new renderer.
An old-renderer viewer keeps the picture at 1920×1080, even in a background tab that still
requests updates. Its Widescreen stretch setting only changes the layout in that browser.

The first viewer sets the width before the first picture, including when a new game process
starts for that player. By default, requests from the older page take effect immediately.
Once a session client reports a [picture shape](architecture.md#session-picture-shape), the
following delays apply to everyone watching that screen, including viewers on the older page.

- The target width must stay unchanged for 400 ms to narrow the picture or 2 seconds to widen
  it. A new target restarts the wait. Returning to the current width cancels the change.
- A disconnected device still counts for 2 seconds, so a quick return at the same width
  leaves the picture alone. When the last session client that reported a shape has been
  gone for 2 seconds, the host resumes immediate resizing.
- If a session client still holds a finger or button down when the change is due, the host
  waits for release for up to 3 more seconds.

When the picture changes, session clients that reported a shape receive `ending` and rejoin
the same player. The host keeps the player's place and game process during this rejoin.

#### Testing picture changes

With the mod tests built and a host running, try the scripted client from the repository root.

```sh
dotnet run --no-build --project tests/CouchCoop.Mod.Tests -- \
  session-shape-client http://127.0.0.1:13337 Alex 2.4@1000 2@3000 2.4@5000
```

Supply the host address, a player ID or unique joinable name, and one or more
`aspect@milliseconds` pairs. Use `name:Alex` for a name-only join, which can allocate a new
place. The schedule starts with the first picture and continues across rejoins. With the
default cap and no other viewers, this example starts at 2520 pixels, narrows to 2160 and
returns to 2520. The last duration leaves time to observe the result.

The client logs sizes, `ending` records, rejoins and the longest gap between complete picture
transactions received across all attempts. It does no drawing, so the gap measures arrival
time only.

### WebTransport for session clients

By default, the host offers session clients WebTransport over UDP for their player's stream.
It always uses BBR congestion control. The page the host serves does not use WebTransport.

The host dialog always uses the default. The earlier one ([Host dialog](#host-dialog)) has a choice, in the
**Native app connection** row under the right-hand card:

| Choice | Saved as | What a client that asks is given | UDP ports the firewall must let in |
| --- | --- | --- | --- |
| **WebTransport** (default) | `shared` | The host's UDP socket, which forwards to the player's game instance | The browser port's number (13337 by default) |
| **WebTransport, extra ports** | `seat` | The UDP port of the player's own game instance; a little less work for the host | One for each client player |
| **WebSocket** | `off` | No WebTransport; a little less CPU, more stutter when packets are lost | None for viewing |

Setting `COUCHCOOP_SESSION_WEBTRANSPORT` to one of the three saved names before launching the host fixes the choice: the
row shows it and cannot be changed. Any other value is ignored. The choice is saved as `app-connection.json` in the
storage the game gives the mod. A game without mod storage has it in `couch-coop/` under the game's local application
data folder. `COUCHCOOP_APP_CONNECTION` names a file to use instead of either. A change applies to joins made after it;
players already connected keep their connection until they rejoin.

- A client also uses WebSocket by itself when UDP does not get through.
- WebTransport needs the net module beside the streaming capture. Without it nothing is offered.
- The stream over WebSocket stays available in every mode. Only a player's own stream has WebTransport; the host's
  view does not.
- `shared`: the instances keep listening on the host machine only. The host offers it only while its UDP socket
  on the browser port is open, and only to clients that reach it over IPv4. If that socket cannot be bound, nothing is
  offered and the host's log says so once.
- `seat`: the instance also listens for WebTransport on every network interface. The port is 13366 for the first
  browser player and ten higher for each next one, so 13366, 13376 and 13386 in a four-player lobby. The QR dialog
  names the range in this choice's description, and below the address unless it has a problem with hosting to report
  there. An instance that was started while another choice was in force, or for the older page, keeps listening on the
  host machine only, and a session client that takes it over is not offered WebTransport.

See [security.md](security.md#webtransport-for-session-clients) for what is forwarded and what the encryption
proves.

### Sound for session clients

A session client that asks is given the audio track of its own player's game instance. There is nothing to turn on
at the host. A player who turns sound on in such a client hears their seat.

- Every player instance with a stream renderer starts with the track, including one started for the older page, as long
  as the optional FMOD module is packaged beside the capture and `COUCHCOOP_AUDIO` is not `off`. Otherwise session
  clients are offered no sound.
- While a client listens, the host renders that instance's sound with the FMOD module, which it loads when first
  needed. Rendering stops when the client turns sound off, leaves, loses its connection or changes seats. It goes on,
  as watching does, when the host stops sharing its view. If the host cannot load the module, or the module or its link
  fails, the client is told that sound is unavailable.
- A client with the track can also set that instance's four game volumes (game volume, music, sound effects and
  ambience), as the game's settings screen does. A volume changed in the game reaches the client. They are that
  player's own in-game volumes, so browser pages hearing the same player follow them too. A client without the track
  is offered none.
- The host's view has no audio track for session clients.
- The older page gets this track only under `COUCHCOOP_STREAM_AUDIO=gsw`.
- If an instance cannot set up its audio, it runs on without the track and says so in its log. Under
  `COUCHCOOP_STREAM_AUDIO=gsw` it stops instead, as it does for any other capture failure.
- To switch it off, set `COUCHCOOP_AUDIO=off` before launching the host. That also turns off the browser pages'
  [seat audio](#seat-audio).

See [security.md](security.md#sound-for-session-clients) for what crosses the network.

## Host dialog

The lobby's QR button, its hotkey and the pause menu's row open the host dialog. It is the one shared with the Couch
Client, from `couch-host/couch_host_ui.pck` in the mod folder. `COUCHCOOP_HOST_DIALOG=old` in the game's environment
makes them open the mod's earlier dialog; any other value counts as unset. The value is read once, when the game starts,
and only one of the two dialogs is used in a game process.

- A pack that is missing or cannot be loaded is logged once (`Shared host dialog unavailable, using original dialog: …`),
  and the earlier dialog is used until the game exits.
- While the shared dialog is in use, the saved **Native app connection** choice is not read and counts as
  **WebTransport** on the shared port ([WebTransport for session clients](#webtransport-for-session-clients)).
  `COUCHCOOP_SESSION_WEBTRANSPORT` still applies, and the saved file is not changed.

## Seat lifetime when the host exits

Closing the host stops new seat launches and reconnects before asking all live seats to stop.
Streaming seats finish their capture disarm through the existing stop signal (SIGTERM on Linux/macOS,
a named event on Windows). Seats share a three-second exit deadline; survivors are then terminated.

On Windows the host lazily creates one Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` and assigns
seats immediately after `Process.Start`. The host retains that handle until seat shutdown finishes;
a crash or forced host termination closes it through the OS and terminates assigned seats too.
If job creation or assignment fails, spawning continues and the host logs one warning. Every Windows
seat also watches `COUCHCOOP_HOST_PID` through a `SYNCHRONIZE` process handle and a one-shot registered
wait, using the existing bounded exit sequence when that handle signals. There is no Windows poll.

`Process.Start` and job assignment are separate calls, so a host killed between them can leave an
unassigned seat. The seat-side watch covers that interval once the mod initializes, including a host
already gone when `OpenProcess` runs. It cannot cover a seat that stalls before loading the mod, or a
host handle that Windows refuses to open; those exceptional cases need manual process cleanup. Linux
and macOS retain their existing host-watchdog behavior.

## Dedicated HTTPS client

Native clients can join the game host directly over local HTTP or trusted HTTPS. To use a separate
web client, set `COUCHCOOP_CLIENT_ORIGIN` to its exact HTTPS origin, for example
`https://client.example`, before starting the host. Use a dedicated origin with no path,
credentials, query or fragment. It must differ from the Website origin and the game host.
There is no default. Leaving it unset keeps the original links and allows native clients to join.

Choose the host and check the game address before joining. Both QR and copy keep the address
in a fragment, which the browser leaves out of its request to the client site.

- **Website** opens a link such as `https://client.example/#host=http://192.168.1.5:13337`
  when the address qualifies for local HTTP and the QR has no tunnel fingerprint. Other Website
  links keep their original destination. Chromium requires local network permission. Use HTTPS,
  the native client or **LAN address** if the browser blocks local HTTP.
- **Domain name** opens a link such as
  `https://client.example/#host=https://192-168-1-5.local-ip.co:13337` after certificate setup.
  HTTPS and HTTP share the listener port. A failed HTTPS connection never switches to HTTP.

Over local HTTP, use a dotted IPv4 address in `10.0.0.0/8`, `172.16.0.0/12`,
`192.168.0.0/16`, `169.254.0.0/16` or exactly `127.0.0.1`. The page served by the game can
also use an HTTP name such as `pc.local`. The host accepts some other addresses of the PC and
its own name too. A device whose own address is neither private nor loopback is accepted only
at a public or VPN address of the PC: see [Session origins](security.md#session-origins).
Other host names require HTTPS.
**HTTP is unencrypted.** Others on the network can read or
change player data and input. Use it only on a trusted network. Live view and extra controls
work over HTTP. Prediction runs code supplied by the host and requires HTTPS.

**LAN address** and **Direct address (HTTPS)** stay unchanged. End active sessions before
switching configurations. Unset the variable and restart the host to restore the original
links and stop allowing the separate site.

## Testing the hosted pages

On Linux, start with both pages staged in a mod directory. The test requires the
`v0.7.4` tag in this checkout, OpenSSL and
the [Couch Client browser test prerequisites](https://github.com/tfoxy/godot-couch-client/blob/main/docs/hosted-web.md#browser-test).
Build the Scenewire capture extension first. The test uses a headless Godot fixture and a
loopback proxy for `game.local`. Firefox uses software WebGL on a private gamescope display.

```sh
dotnet build tests/CouchCoop.Mod.Tests -p:CouchCoopBuildToLocalMods=false
scripts/test-hosted-web.sh /path/to/staged/couchcoop
```

Append one or more of `chrome`, `firefox` and `webkit` to select browsers. Each runs over HTTP
and HTTPS, waits for the first picture and uses a control supplied by the layer B profile.
The HTTPS test also upgrades the service worker from v0.7.4 and opens a mirror viewer on
the same host screen.

## Diagnostic switches

These environment variables are for development and QA. Set them in the game's environment before launch;
players never need them, and each is off (or at its default) when unset.

- `COUCHCOOP_SESSION_A=0` turns off local aiming and hand layout (layer A) while keeping the extra controls and
  immediate card movement (layer B). The host offers A by default when the build includes the predictor and B is
  enabled. `COUCHCOOP_SESSION_B=0` disables both layers and keeps the live view (layer C).
- `COUCHCOOP_ROSTER_TRACE=1` logs the change signature of every read the roster observer makes to `godot.log`, so
  a live session can compare the last one with the real roster at a settled moment. Default: off.
- `COUCHCOOP_AUDIO_DIAG=1` writes `[audio-diag]` lines (per-stage audio timings, losses and a final seal line) to
  `godot.log` for the audio QA leg. Default: off.
- `COUCHCOOP_PARTICLE_DIAG=1` in a development build writes a `[stream-particles] measurement` line to the
  drawing process's `godot.log` after an explicit Still particles settings request, even if the value is
  unchanged. It includes the number of visible CPU emitters eligible for freezing (including those held), the
  number held, and cumulative process CPU time. Default: off. The measurement is omitted from release builds.
  For an isolated, already-running instance with an active capture, run the following using its PID and log
  and the player ID from the allocating host's `/client/session/players.json`. Keep a stream viewer connected
  to the measured screen throughout the run so its capture stays armed.

  ```sh
  node scripts/measure-still-particles.mjs --port PORT --player-id ID --pid PID --log GAME_LOG
  ```

  The tool compares four alternating 12-second legs with two seconds of settling after each switch. Choose
  `--shader-mode parametersOnly` if the other session viewers use parameter-only shaders. Its JSON records each
  leg's process CPU time, elapsed time and emitter counts at the start and end. A CPU percentage of 100
  represents one full core.
  The tool refuses a comparison with no active emitters or an unconfirmed hold or release, and restores the
  original setting when it finishes. If its control connection closes, it tries to rejoin once to restore the
  setting and reports any restoration failure.
- `COUCHCOOP_HEADLESS_DEATH_DELAY_CAP=<seconds>` is the timeout for one boss death effect that would otherwise
  wait forever while a windowless instance has its animations frozen. Other deaths, and instances whose
  animations are not frozen, are unaffected. Only a positive number takes effect. Default: 10.
- `COUCHCOOP_PRERENDER_BACKGROUNDS=1` fills the static background cache in the background at startup, the same as
  passing `--prerender-backgrounds` on the game's command line. Default: off.
- `COUCHCOOP_HEADLESS_WRAPPER="<command> --"` puts a command in front of the game executable when the host
  launches a headless seat. Use a command or script that ends by `exec`-ing its arguments (`exec "$@"`), so the
  host holds the game's own process id. A wrapper that stays alive as the game's parent, such as a compositor,
  still works but loses the seat status-file fallback. Seats never inherit it. Default: unset, which launches
  the game executable directly.

## Artifact Policy

Do not commit `.sts2/`, `sts2.local.yaml`, official STS2 assets, copied game DLLs, generated `__sts2_assets__`, screenshots, visual baselines, build output, frontend `dist/`, or `node_modules/`.

Use ignored local paths such as:

- `.sts2/` for generated MSBuild props, validation artifacts, screenshots, baselines, and asset extracts.
- `.sts2/branches/<name>/` for a registered second game install (see "Two game installs on one machine").
- `sts2.local.yaml` for machine-specific game paths.

## Upstream Boundary

CouchCoop owns co-op product behavior: browser DTO envelopes, URL layout, session identity, per-viewer state and state shaping, hosted SPA/server behavior, QR overlay, screen UX, frontend visual policy, and validation policy for the CouchCoop browser product.

spirectl owns reusable STS2 tooling: runtime state, semantic actions, fixtures/scenarios, render snapshots, asset extraction, asset keys/bytes, fonts, screenshots, screenshot diff, diagnostics, and reusable validation helpers.

More specifically, CouchCoop-specific browser envelopes, hosted URL layout, QR overlay behavior, and product visual policy stay in this repository. Generic STS2 assets, extracted bytes, key fonts, render snapshots, game screenshots, and screenshot diff tooling belong upstream in `../spirectl` and should be consumed through embedded `spirectl` libraries where runtime code needs them.

The shipped mod must use embedded `spirectl` libraries and must not require players to install the `sts2` CLI.

Missing reusable STS2 support belongs in ../spirectl; do not hide gaps with CouchCoop-local reflection, asset extraction, fixture, screenshot, or diff shims.

## Direct-IP HTTPS

Select **Direct address (HTTPS)** in the native QR dialog, then **Prepare host**. This optional method
uses a persistent per-user local CA and a certificate for the selected IPv4 address. Export the public
root and install trust on each client using [the platform setup instructions](direct-ip-https.md).
No hostname, public DNS, certificate-provider download, or internet access is required. It uses the
browser server's actual bound port, shared with HTTP, and leaves hostname HTTPS independently available.

The `direct-https` QR preference remembers the method without creating identity. Re-selecting the method
opens native setup, including the full CA fingerprint, expiry, public export and confirmed CA replacement.
Trust storage is deliberately separate from disposable caches and mod files; do not delete or copy its
private contents as part of normal mod updates. There is no custom certificate-import configuration.
