#!/usr/bin/env python3
"""Verify a mod payload's client-pack/ directory against the Couch Client pack format.

The directory must hold exactly `manifest` (the signed envelope the host serves as manifest.json) and
the `<sha256>.pck` its inner manifest names. The envelope signature must verify over the exact inner
manifest bytes (RSA PKCS#1 v1.5, SHA-256, a key of at least 3072 bits), every inner field must pass the
checks the app's shell applies (game, packId, packVersion, entry, coreApi, renderStream, settings, presets
and publisher), and the PCK must match the declared size and SHA-256. Prints {packVersion, sha256, size, publisherId, fingerprint} as JSON.
The envelope is format 2; the inner manifest may be format 2 or 3 (format 3 adds settings metadata and
presets, checked by the vendored copy of the shell's settings rules in lib/).
Standard library plus the OpenSSL CLI, so the release gate needs no Couch Client checkout.
"""

import argparse
import base64
import binascii
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent / "lib"))
import couch_client_settings_schema as settings_schema  # noqa: E402

MAX_SIZE = 268435456
ENVELOPE_KEYS = {"format", "manifest", "signature", "publicKeyPem"}
INNER_KEYS = {"format", "game", "packId", "packVersion", "sha256", "size", "entry", "coreApi",
              "renderStream", "settings", "publisher"}
INNER_KEYS_3 = INNER_KEYS | {"presets"}
HEX64 = re.compile(r"[0-9a-f]{64}")
PACK_ID = re.compile(r"[a-z0-9][a-z0-9-]{0,31}")
PUBLISHER_ID = re.compile(r"[a-z0-9][a-z0-9-]{0,63}")
# The core API version the shell implements; a manifest whose coreApi range excludes it is refused.
CORE_API = 1


class PackError(Exception):
    pass


def b64(value, label):
    # The shell decodes only canonical padded base64 that round-trips to the same text.
    if not isinstance(value, str):
        raise PackError(f"{label} is not a base64 string")
    try:
        raw = base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError) as error:
        raise PackError(f"{label} is not valid base64") from error
    if not raw or base64.b64encode(raw).decode("ascii") != value:
        raise PackError(f"{label} is not canonical base64")
    return raw


def short_string(value):
    return isinstance(value, str) and 1 <= len(value) <= 64


def integer(value):
    return type(value) is int


def clean_segments(path):
    return "\\" not in path and not {"", ".", ".."}.intersection(path.removeprefix("res://").split("/"))


def validate_inner(inner):
    """The shell's checks on a verified inner manifest (docs/pack-format.md in the Couch Client)."""
    if not isinstance(inner, dict) or not integer(inner.get("format")) or inner["format"] not in (2, 3):
        raise PackError("inner manifest format is not the integer 2 or 3")
    format_ = inner["format"]
    if set(inner) != (INNER_KEYS_3 if format_ == 3 else INNER_KEYS):
        raise PackError(f"inner manifest does not have exactly the format {format_} keys")
    if not short_string(inner["game"]) or not short_string(inner["packVersion"]):
        raise PackError("inner manifest game or packVersion is not a string of 1-64 characters")
    pack_id = inner["packId"]
    if not isinstance(pack_id, str) or not PACK_ID.fullmatch(pack_id):
        raise PackError("inner manifest packId is invalid")
    if not isinstance(inner["sha256"], str) or not HEX64.fullmatch(inner["sha256"]):
        raise PackError("inner manifest sha256 is not 64 lowercase hex digits")
    if not integer(inner["size"]) or not 1 <= inner["size"] <= MAX_SIZE:
        raise PackError("inner manifest size is out of range")
    entry = inner["entry"]
    if (not isinstance(entry, str) or not entry.startswith(f"res://packs/{pack_id}/")
            or not entry.endswith(".tscn") or not clean_segments(entry)):
        raise PackError("inner manifest entry is outside the pack prefix or is not a .tscn")
    api = inner["coreApi"]
    if (not isinstance(api, dict) or set(api) != {"min", "max"} or not integer(api["min"])
            or not integer(api["max"]) or api["min"] > api["max"]):
        raise PackError("inner manifest coreApi range is invalid")
    if not api["min"] <= CORE_API <= api["max"]:
        raise PackError(f"inner manifest coreApi range excludes the shell's core API {CORE_API}")
    streams = inner["renderStream"]
    if not isinstance(streams, list) or not all(isinstance(protocol, str) for protocol in streams):
        raise PackError("inner manifest renderStream is not an array of strings")
    if not settings_schema.valid_settings(inner["settings"], format_):
        raise PackError("inner manifest settings are invalid")
    if format_ == 3 and not settings_schema.valid_presets(inner["presets"], inner["settings"]):
        raise PackError("inner manifest presets are invalid")
    publisher = inner["publisher"]
    if (not isinstance(publisher, dict) or set(publisher) != {"id", "name"}
            or not isinstance(publisher["id"], str) or not PUBLISHER_ID.fullmatch(publisher["id"])
            or not short_string(publisher["name"])):
        raise PackError("inner manifest publisher is not exactly a valid id and name")


def openssl(*args, data=b""):
    result = subprocess.run(["openssl", *args], input=data, capture_output=True)
    return result.returncode, result.stdout


def verify(directory, expected_fingerprint):
    if not directory.is_dir():
        raise PackError("client-pack/ is missing")
    names = sorted(entry.name for entry in directory.iterdir())
    manifest_path = directory / "manifest"
    if not manifest_path.is_file() or manifest_path.is_symlink():
        raise PackError("client-pack/manifest is missing")
    try:
        envelope = json.loads(manifest_path.read_bytes().decode("utf-8"))
    except (UnicodeDecodeError, ValueError) as error:
        raise PackError("client-pack/manifest is not UTF-8 JSON") from error
    if not isinstance(envelope, dict) or set(envelope) != ENVELOPE_KEYS or envelope["format"] != 2 \
            or type(envelope["format"]) is not int:
        raise PackError("client-pack/manifest is not a format 2 envelope")
    inner_bytes = b64(envelope["manifest"], "envelope manifest")
    signature = b64(envelope["signature"], "envelope signature")
    pem = envelope["publicKeyPem"]
    if not isinstance(pem, str):
        raise PackError("envelope publicKeyPem is not a string")
    lines = pem.strip().splitlines()
    if not pem.isascii():
        raise PackError("envelope publicKeyPem is not ASCII")
    if len(lines) < 3 or lines[0] != "-----BEGIN PUBLIC KEY-----" or lines[-1] != "-----END PUBLIC KEY-----":
        raise PackError("envelope publicKeyPem is not a PEM public key")
    der = b64("".join(lines[1:-1]), "envelope public key")
    fingerprint = hashlib.sha256(der).hexdigest()

    with tempfile.TemporaryDirectory() as scratch:
        key_path = Path(scratch) / "publisher.pem"
        signature_path = Path(scratch) / "manifest.sig"
        try:
            key_path.write_text(pem, encoding="ascii")
        except UnicodeEncodeError as error:
            raise PackError("envelope publicKeyPem is not ASCII") from error
        signature_path.write_bytes(signature)
        code, text = openssl("pkey", "-pubin", "-in", str(key_path), "-noout", "-text_pub")
        bits = re.search(rb"Public-Key: \((\d+) bit\)", text)
        if code or not bits or b"Modulus:" not in text:
            raise PackError("publisher key is not an RSA public key")
        if int(bits.group(1)) < 3072:
            raise PackError("publisher key has fewer than 3072 bits")
        code, _ = openssl("dgst", "-sha256", "-verify", str(key_path), "-signature", str(signature_path),
                          "-sigopt", "rsa_padding_mode:pkcs1", data=inner_bytes)
        if code:
            raise PackError("client-pack/manifest signature does not verify")

    try:
        inner = json.loads(inner_bytes.decode("utf-8"))
    except (UnicodeDecodeError, ValueError) as error:
        raise PackError("inner manifest is not UTF-8 JSON") from error
    validate_inner(inner)
    sha, size, publisher = inner["sha256"], inner["size"], inner["publisher"]

    pack_name = f"{sha}.pck"
    if names != sorted(["manifest", pack_name]):
        extra = sorted(set(names) - {"manifest", pack_name})
        if pack_name not in names:
            raise PackError(f"client-pack/{pack_name} named by the manifest is missing")
        raise PackError(f"client-pack/ holds files other than the manifest and its PCK: {', '.join(extra)}")
    pack_path = directory / pack_name
    if not pack_path.is_file() or pack_path.is_symlink():
        raise PackError(f"client-pack/{pack_name} is not a regular file")
    digest = hashlib.sha256()
    actual_size = 0
    with pack_path.open("rb") as pack:
        for chunk in iter(lambda: pack.read(1 << 20), b""):
            digest.update(chunk)
            actual_size += len(chunk)
    if actual_size != size:
        raise PackError(f"client-pack/{pack_name} is {actual_size} bytes, the manifest declares {size}")
    if digest.hexdigest() != sha:
        raise PackError(f"client-pack/{pack_name} does not match its SHA-256")

    if expected_fingerprint and fingerprint != expected_fingerprint:
        raise PackError(f"client pack publisher fingerprint {fingerprint} is not the expected {expected_fingerprint}")
    return {"packVersion": inner["packVersion"], "sha256": sha, "size": size,
            "publisherId": publisher["id"], "fingerprint": fingerprint}


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("directory", type=Path, help="the payload's client-pack/ directory")
    parser.add_argument("--expected-fingerprint", default="", help="required publisher key fingerprint")
    args = parser.parse_args()
    try:
        print(json.dumps(verify(args.directory, args.expected_fingerprint), sort_keys=True))
    except (OSError, PackError) as error:
        sys.exit(f"client pack: {error}")


if __name__ == "__main__":
    main()
