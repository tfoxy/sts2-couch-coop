# Couch seat client pack

This GDScript pack joins a CouchCoop seat through the native Couch Client shell's coreApi 1.
The shell provides Scenewire's native receiver. The pack sends taps as left-button press/release
pairs with the current presentation epoch.
The overlay shows connection status and the last input result. Reconnect and hand
raising are outside this spike.

The settings screen in the native shell offers Refresh rate and Widescreen stretch. Their
definitions are shared with the browser in `frontend/src/mirror/seatSettings.json`. The build
embeds the native settings array in the pack and signs those definitions and native preset values
into the manifest. The pack applies the resolved settings at session start, using the same
defaults for any missing values.
Refresh rate sets the seat's game frame-rate cap once access is allowed. Widescreen stretch
requests the window's aspect ratio when enabled; disabling it uses the host's standard 1920×1080
presentation.

## Build and offline tests

Install the non-mono Godot 4.8 editor through mise (`mise install godot@4.8-stable`; the game keeps its own engine), along with Python 3, OpenSSL, Node.js with
TypeScript module support, and the repository's frontend dependencies. The pack requires
`render-stream/24` and advertises that version in its manifest. The build uses the PCK reader and
the signing tool from `../godot-couch-client` (from a linked worktree, the main checkout's sibling).
Override the checkout if needed.

```sh
export COUCHCOOP_COUCH_CLIENT_ROOT=/path/to/godot-couch-client
client-pack/build.sh
client-pack/test.sh
```

`COUCH_PACK_GODOT` can override the editor executable. The build checks the PCK's resource paths
and writes a signed format-3 inner manifest in a format-2 envelope and content-addressed PCK to
`client-pack/build/client-pack/manifest.json` and `client-pack/build/client-pack/<sha256>.pck`.
The pack file listing is saved as `client-pack/build/pack-files.json`.

Set `COUCH_PACK_SIGNING_KEY` to the path of a private RSA PEM with at least 3072 bits outside the
checkout. A clone without the private companion requires this variable. With the companion at
`private/` and the variable unset, the build uses `private/keys/couch-pack-dev.pem`. It creates
an RSA-3072 key with permissions `0600` on first use and writes a `private/keys/.gitignore` to keep
keys out of the companion's Git status. Every build prints the publisher fingerprint.

The publisher is `couch-coop` ("Couch Co-op") only when `COUCH_PACK_SIGNING_KEY` is set and
`COUCH_PACK_DEV_PUBLISHER` is not. Otherwise it is `couch-coop-dev` ("Couch Co-op (development)").
The app pins `couch-coop` to the couch release key, so only release builds use that ID; see
`docs/commit-and-release.md`, "The native client pack". `COUCH_PACK_VERSION` sets the pack version;
without it the build uses `<package version>+<short commit>`, with `.dirty` for a modified tree.

Install `build/client-pack/manifest.json` as `client-pack/manifest` beside the mod's `frontend/`
directory, with the named `<sha256>.pck` in the same `client-pack/` directory. The extensionless
filename keeps the game from treating the file as a mod manifest during its recursive scan for
`.json` files. The host
serves the files at `/client-pack/manifest.json` and `/client-pack/<sha256>.pck` on its browser port.
These URLs are public. The manifest is revalidated on reuse, and the hash-named pack can be cached
for a year. The native shell verifies the manifest signature and the pack hash.

`test.sh` rebuilds, runs the fake-host tests and the signed pack test in headless Godot, then runs the
frontend parity test.
The fake host checks both WebSocket URLs, join and renderer messages, seat settings (including
their defaults, non-default values and the access gate), the first-frame receipt,
readiness/access/epoch gates, input results, direct window mounting without a SubViewport,
the overlay's content coordinates, opt-in diagnostics, receiver configuration defaults
and overrides, and credential-free logs. It captures four raw input
strings at epochs 42 and 43. The parity test drives the actual frontend `createStreamInput` and
`connectMirrorClient` implementations and compares both parsed fields and the exact JSON strings.
To rerun parity against the latest capture:

```sh
node frontend/node_modules/vitest/vitest.mjs run --config client-pack/tests/vitest.config.mts
```

The control contract tests use a stub coreApi and a signal-driven receiver view. The signed pack test
also serves the pack on a loopback port and runs it through a prebuilt desktop shell. It verifies that
the shell mounts the signed pack, initializes the entry and sends join and renderer messages to the fake
host. This leg skips if `build/shell` is missing in the app checkout. Build the shell there with
`scripts/build-android-shell.sh` to enable the leg. Logs and captures stay in ignored `build/`.

## Run in the Couch Client shell

Serve the signed pack with the Couch Client static pack server.

```sh
COUCHCOOP_COUCH_CLIENT_ROOT="${COUCHCOOP_COUCH_CLIENT_ROOT:-../godot-couch-client}"
python3 "$COUCHCOOP_COUCH_CLIENT_ROOT/scripts/serve-pack.py" \
  --directory "$PWD/client-pack/build" --port 8765
```

The shell fetches `/client-pack/manifest.json`, verifies the signature and pack hash, then instantiates
`res://packs/couch-seat/entry.tscn`. In another terminal, set `PACK_FINGERPRINT` to the fingerprint
printed by the build and start the prebuilt desktop shell in headless mode.

```sh
COUCHCOOP_COUCH_CLIENT_ROOT="${COUCHCOOP_COUCH_CLIENT_ROOT:-../godot-couch-client}"
source scripts/lib/client-pack-godot.sh
GODOT_EDITOR="$(couch_pack_godot)"
"$GODOT_EDITOR" --headless --path "$COUCHCOOP_COUCH_CLIENT_ROOT/build/shell" -- \
  --pack-base=http://127.0.0.1:8765 \
  --trust-fingerprint="$PACK_FINGERPRINT" \
  --host-origin=http://127.0.0.1:13337 \
  '--player-name=Native client'
```

Automated rendered checks use a private headless compositor. Live game runs, shell/device launch
and `adb reverse` are run by hand, outside these scripts. For the Android shell, reverse both 8765
(pack server) and 13337 (host), and pass the same shell arguments through its launch configuration.

The shell passes its selected host and player name to the pack, with development defaults of
`http://127.0.0.1:13337` and `Native client`. Set `COUCH_PACK_DIAGNOSTICS=1` for per-message
type/size and input-result logs. Developer overrides use environment variables first, then
`--rs-env=NAME=VALUE` arguments.
The control socket uses `watch=0` for sessions and join coordination without a scene feed; the
seat socket retains `watch=1` for renderer admission and input. Both keep the host's required selectors.
Scenewire's `RS_RECEIVER_*` overrides remain available. The pack enables `fit_presentation`
before mounting one receiver directly under the pack root, drawing into the shell window without
an intermediate viewport or texture presenter. The receiver fits the
host content to the window with centered black bars and updates the fit on resize. Taps stay in full
host presentation pixels; releases in bars emit nothing. The status and input-result labels share
the receiver's content coordinates on a CanvasLayer above the stream. At the first submitted frame,
the pack copies the receiver's adopted canvas transform to that layer so the text scales with the
content and does not intercept taps. Window content scaling handles subsequent resizes.
Tokens stay in the descriptor/receiver transport and are redacted from receiver log messages.

The shell provides per-pack cache and state directories. The pack uses a warm cache, summary logs
and an `applied.json` state report by default. It sets `RS_RECEIVER_RECEIVED_MAX_BYTES=0` to disable
received-wire evidence writes and `RS_RECEIVER_MEMORY_BUDGET_BYTES=134217728` (128 MiB) to budget cached resource payloads in
memory. This is a cache budget, not a cap on total process memory. Both defaults can be overridden
by environment variables or `--rs-env=NAME=VALUE` arguments; environment variables take precedence.
For example, `--rs-env=RS_RECEIVER_RECEIVED_MAX_BYTES=1048576` enables up to 1 MiB of wire evidence,
and `--rs-env=RS_RECEIVER_MEMORY_BUDGET_BYTES=268435456` raises the payload budget to 256 MiB.
