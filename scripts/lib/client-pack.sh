#!/usr/bin/env bash
# Source to install a built native client pack into a mod payload, the same way for a release and a
# local deploy. The host serves <payload>/client-pack/ (beside frontend/) at /client-pack/: the manifest
# as manifest.json and the PCK under its own SHA-256. The manifest is stored without an extension because
# the game reads every .json file in the mod directory as a mod manifest.

# Prints the SHA-256 the signed inner manifest of <manifest.json> names.
couchcoop_client_pack_sha256() {
  python3 -I -c '
import base64, json, sys
envelope = json.load(open(sys.argv[1], encoding="utf-8"))
print(json.loads(base64.b64decode(envelope["manifest"], validate=True))["sha256"])
' "$1"
}

# couchcoop_install_client_pack <built dir> <payload dir>
# <built dir> is client-pack/build.sh's output (manifest.json and <sha256>.pck files). Replaces any
# earlier <payload>/client-pack/ so a stale PCK never ships beside the new manifest.
couchcoop_install_client_pack() {
  local built="$1" payload="$2" sha
  sha="$(couchcoop_client_pack_sha256 "$built/manifest.json")" || {
    echo "client pack: unreadable manifest at $built/manifest.json" >&2; return 1;
  }
  [[ "$sha" =~ ^[0-9a-f]{64}$ && -f "$built/$sha.pck" ]] || {
    echo "client pack: $built has no PCK for the manifest's sha256 $sha" >&2; return 1;
  }
  rm -rf "$payload/client-pack"
  mkdir -p "$payload/client-pack"
  cp "$built/manifest.json" "$payload/client-pack/manifest"
  cp "$built/$sha.pck" "$payload/client-pack/$sha.pck"
}

# couchcoop_client_pack_summary <installed manifest>
# Prints {packVersion, sha256, publisherId, fingerprint} as JSON. The fingerprint is the SHA-256 of
# the DER SubjectPublicKeyInfo inside the envelope's public PEM, as the app computes it.
couchcoop_client_pack_summary() {
  python3 -I -c '
import base64, hashlib, json, sys
envelope = json.load(open(sys.argv[1], encoding="utf-8"))
inner = json.loads(base64.b64decode(envelope["manifest"], validate=True))
der = base64.b64decode("".join(envelope["publicKeyPem"].strip().splitlines()[1:-1]), validate=True)
print(json.dumps({"packVersion": inner["packVersion"], "sha256": inner["sha256"],
                  "publisherId": inner["publisher"]["id"], "fingerprint": hashlib.sha256(der).hexdigest()}))
' "$1"
}
