# Couch seat client pack

This GDScript pack joins a CouchCoop seat and displays its render-stream through Scenewire's native
receiver. It sends taps as left-button press/release pairs with the current presentation epoch.
The overlay shows connection status and the last input result. Reconnect, settings and hand
raising are outside this spike.

## Build and offline tests

Prerequisites: the non-mono Godot 4.5.1 editor installed through mise, Python 3, Node.js with
TypeScript module support, and the repository's installed frontend dependencies. The native receiver
lives under `render-stream/` in the sibling `../godot-scenewire` checkout, and the shell app in the
sibling `../godot-couch-client` checkout. Set `COUCHCOOP_SCENEWIRE_ROOT` to use a different
Scenewire checkout:

```sh
export COUCHCOOP_SCENEWIRE_ROOT=/path/to/godot-scenewire
client-pack/build.sh
client-pack/test.sh
```

`COUCH_PACK_GODOT` can override the editor executable. The build copies receiver scripts from
`$COUCHCOOP_SCENEWIRE_ROOT/render-stream/receiver/` into ignored staging; it never writes to
Scenewire. It exports `client-pack/build/manifest.json` and `client-pack/build/<sha256>.pck`, then checks
that the pack contains no native binaries or test scripts. Receiver source hashes and the pack
file listing are also saved under `build/`.

Install `build/manifest.json` as `client-pack/manifest` beside the mod's `frontend/` directory, with
the named `<sha256>.pck` in the same `client-pack/` directory. The extensionless filename keeps the
game from treating the file as a mod manifest during its recursive scan for `.json` files. The host
serves the files at `/client-pack/manifest.json` and `/client-pack/<sha256>.pck` on its browser port.
These URLs are public. The manifest is revalidated on reuse, and the hash-named pack can be cached
for a year. The native shell verifies the manifest signature and the pack hash.

`test.sh` rebuilds, runs fake-host/headless-Godot tests, then runs the frontend parity test.
The fake host checks both WebSocket URLs, join and renderer messages, the first-frame receipt,
readiness/access/epoch gates, input results, direct window mounting without a SubViewport,
the overlay's content coordinates, opt-in diagnostics, receiver configuration defaults
and overrides, and credential-free logs. It captures four raw input
strings at epochs 42 and 43. The parity test drives the actual frontend `createStreamInput` and
`connectMirrorClient` implementations and compares both parsed fields and the exact JSON strings.
To rerun parity against the latest capture:

```sh
node frontend/node_modules/vitest/vitest.mjs run --config client-pack/tests/vitest.config.mts
```

Offline tests replace only the receiver view with a signal-driven fake; they do not prove live
rendering, device input mapping or host admission. Logs and captures stay in ignored `build/`.

## Run in the Couch Client shell

The shell app is built in godot-couch-client (`scripts/build-android-shell.sh`, output in its
`build/`). Serve this pack with its static pack server, leaving its checkout untouched:

```sh
COUCH_CLIENT_ROOT="${COUCH_CLIENT_ROOT:-../godot-couch-client}"
mkdir -p client-pack/build/serve/client-pack
cp client-pack/build/manifest.json client-pack/build/*.pck client-pack/build/serve/client-pack/
python3 "$COUCH_CLIENT_ROOT/scripts/serve-pack.py" \
  --directory "$PWD/client-pack/build/serve" --port 8765
```

The shell fetches `/client-pack/manifest.json`, verifies the named pack's SHA-256 and instantiates
`res://couch/entry.tscn`. In another terminal, a prepared desktop shell can be launched with:

```sh
GODOT_EDITOR="${COUCH_PACK_GODOT:-$(mise where godot@4.5.1-stable)/Godot_v4.5.1-stable_linux.x86_64}"
"$GODOT_EDITOR" --path "$COUCH_CLIENT_ROOT/build/shell" -- \
  --pack-base=http://127.0.0.1:8765 \
  --rs-env=COUCH_HOST_ORIGIN=http://127.0.0.1:13337 \
  '--rs-env=COUCH_PLAYER_NAME=Native client'
```

Automated rendered checks use a private headless compositor. Live game runs, shell/device launch
and `adb reverse` are run by hand, outside these scripts. For the Android shell, reverse both 8765
(pack server) and 13337 (host), and pass the same shell arguments through its launch configuration.

Pack configuration uses environment variables first, then `--rs-env=NAME=VALUE` arguments:
`COUCH_HOST_ORIGIN` defaults to `http://127.0.0.1:13337`, and `COUCH_PLAYER_NAME` to `Native client`.
`COUCH_PACK_DIAGNOSTICS=1` enables per-message type/size and input-result logs (default off).
The control socket uses `watch=0` for sessions and join coordination without a scene feed; the
seat socket retains `watch=1` for renderer admission and input. Both keep the host's required selectors.
Scenewire's `RS_RECEIVER_*` options remain available. The pack requires a receiver with `fit_presentation`
support. It enables that option before mounting one receiver directly under the pack root, drawing
into the shell window without an intermediate viewport or texture presenter. The receiver fits the
host content to the window with centered black bars and updates the fit on resize. Taps stay in full
host presentation pixels; releases in bars emit nothing. The status and input-result labels share
the receiver's content coordinates on a CanvasLayer above the stream. At the first submitted frame,
the pack copies the receiver's adopted canvas transform to that layer so the text scales with the
content and does not intercept taps. Window content scaling handles subsequent resizes.
Tokens stay in the descriptor/receiver transport and are redacted from receiver log messages.

The pack defaults `RS_RECEIVER_RECEIVED_MAX_BYTES=0` to disable received-wire evidence writes,
and `RS_RECEIVER_MEMORY_BUDGET_BYTES=134217728` (128 MiB) to budget cached resource payloads in
memory. This is a cache budget, not a cap on total process memory. Both defaults can be overridden
by environment variables or `--rs-env=NAME=VALUE` arguments; environment variables take precedence.
For example, `--rs-env=RS_RECEIVER_RECEIVED_MAX_BYTES=1048576` enables up to 1 MiB of wire evidence,
and `--rs-env=RS_RECEIVER_MEMORY_BUDGET_BYTES=268435456` raises the payload budget to 256 MiB.
