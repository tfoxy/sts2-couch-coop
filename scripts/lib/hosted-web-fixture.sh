#!/usr/bin/env bash
# The hosted page's installed file names, for synthetic release archives.
set -euo pipefail
receiver="receiver/$(printf '%064d' 1)"
mkdir -p "$1/assets" "$1/icons" "$1/$receiver"
for file in index.html offline.html offline-{de,es-419,es-ES,fr,it,ja,ko,pl,pt-BR,ru,th,tr,zh-Hans}.html \
    assets/texts-{de,es-419,es-ES,fr,it,ja,ko,pl,pt-BR,ru,th,tr,zh-Hans}-fixture.js headers.txt licenses.txt manifest.webmanifest sw.js \
    icons/icon-{180,192,512}.png assets/hosted-fixture.css \
    assets/{hosted,guest_validator,predictor-worker,client,webtransport}-fixture.js \
    assets/{couch_client_core_wasm_bg,guest_validator_bg}-fixture.wasm \
    "$receiver"/{build.txt,rs_gsw_wasm_client.js,rs_gsw_wasm_bg.wasm,basis-worker.js,basis_transcoder.wasm}; do
  printf 'fixture %s\n' "$file" > "$1/$file"
done
