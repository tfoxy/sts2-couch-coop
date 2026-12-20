#!/usr/bin/env python3
"""Test fixture: write a signed client pack (inner format 2 by default) as package-release.sh installs it.

usage: client-pack-fixture.py <client-pack dir> <pack version> <private key PEM> [<inner overrides JSON>]

Replaces <dir> with `manifest` (the envelope, extensionless) and `<sha256>.pck`, then prints the
build-info.txt clientPack record {packVersion, sha256, publisherId, fingerprint} as JSON. The PCK is
placeholder bytes: the release gate checks the signature, hash and size, not the PCK directory. The
optional overrides object replaces inner manifest keys before signing (null removes a key), so a test can
sign a manifest the app would refuse.
"""

import base64
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys


def main():
    out, version, key = Path(sys.argv[1]), sys.argv[2], sys.argv[3]
    pck = b"GDPC fixture pack\n"
    sha = hashlib.sha256(pck).hexdigest()
    publisher = {"id": "couch-coop", "name": "Couch Co-op"}
    fields = {
        "format": 2, "game": "sts2", "packId": "couch-seat", "packVersion": version, "sha256": sha,
        "size": len(pck), "entry": "res://packs/couch-seat/entry.tscn", "coreApi": {"min": 1, "max": 1},
        "renderStream": ["render-stream/24"], "settings": [], "publisher": publisher,
    }
    for field, value in (json.loads(sys.argv[4]) if len(sys.argv) > 4 else {}).items():
        if value is None:
            fields.pop(field, None)
        else:
            fields[field] = value
    inner = json.dumps(fields, separators=(",", ":")).encode()
    signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", key, "-sigopt", "rsa_padding_mode:pkcs1"],
                               input=inner, capture_output=True, check=True).stdout
    pem = subprocess.run(["openssl", "pkey", "-in", key, "-pubout"], capture_output=True, check=True).stdout.decode()
    der = base64.b64decode("".join(pem.strip().splitlines()[1:-1]))
    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True)
    (out / f"{sha}.pck").write_bytes(pck)
    (out / "manifest").write_text(json.dumps({
        "format": 2, "manifest": base64.b64encode(inner).decode(), "signature": base64.b64encode(signature).decode(),
        "publicKeyPem": pem,
    }, indent=2) + "\n")
    print(json.dumps({"packVersion": version, "sha256": sha, "publisherId": str(fields.get("publisher", {}).get("id", ""))
                      if isinstance(fields.get("publisher"), dict) else "",
                      "fingerprint": hashlib.sha256(der).hexdigest()}))


if __name__ == "__main__":
    main()
