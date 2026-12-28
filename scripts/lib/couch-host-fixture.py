#!/usr/bin/env python3
"""Synthetic host libraries for the packaging tests: only the headers and tables the check reads.

usage: couch-host-fixture.py linux|windows|macos OUT_DIR [mode]
modes: valid, missing-export, wrong-arch; macOS also one-arch, unsigned, x86_64-missing-export
"""

from importlib import import_module
from pathlib import Path
import struct
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
EXPORTS = sorted(import_module("couch-host-library").EXPORTS)


def strings(names):
    table, offsets = bytearray(b"\0"), []
    for name in names:
        offsets.append(len(table))
        table += name.encode() + b"\0"
    return offsets, bytes(table)


def elf(names, wrong_arch):
    offsets, table = strings(names)
    symbols = b"".join(struct.pack("<IBBHQQ", offset, 0x12, 0, 1, 0, 0) for offset in offsets)
    symbols_at, strings_at = 64 + 3 * 64, 64 + 3 * 64 + len(symbols)
    header = struct.pack("<4s5B7xHHIQQQIHHHHHH", b"\x7fELF", 2, 1, 1, 0, 0, 3, 183 if wrong_arch else 62,
                         1, 0, 0, 64, 0, 64, 0, 0, 64, 3, 0)
    sections = bytes(64)
    sections += struct.pack("<IIQQQQIIQQ", 0, 11, 0, 0, symbols_at, len(symbols), 2, 0, 8, 24)
    sections += struct.pack("<IIQQQQIIQQ", 0, 3, 0, 0, strings_at, len(table), 0, 0, 1, 0)
    return header + sections + symbols + table


def pe(names, wrong_arch):
    base, raw = 0x1000, 0x200
    names_at = 40
    cursor = names_at + 4 * len(names)
    pointers, text = [], bytearray()
    for name in names:
        pointers.append(base + cursor + len(text))
        text += name.encode() + b"\0"
    edata = struct.pack("<6I4I", 0, 0, 0, 0, 1, len(names), len(names), 0, base + names_at, 0)
    edata += struct.pack(f"<{len(pointers)}I", *pointers) + bytes(text)
    optional = bytearray(240)
    struct.pack_into("<H", optional, 0, 0x20B)
    struct.pack_into("<II", optional, 112, base, len(edata))
    section = struct.pack("<8sIIIIIIHHI", b".edata", len(edata), base, len(edata), raw, 0, 0, 0, 0, 0)
    head = bytearray(0x40)
    head[:2] = b"MZ"
    struct.pack_into("<I", head, 0x3C, 0x40)
    head += struct.pack("<4sHHIIIHH", b"PE\0\0", 0x14C if wrong_arch else 0x8664, 1, 0, 0, 0,
                        len(optional), 0x2022)
    head += optional + section
    return bytes(head).ljust(raw, b"\0") + edata


def macho(names, mode):
    def dylib(cmd, name):
        name = name.encode() + b"\0"
        length = (24 + len(name) + 7) & ~7
        return struct.pack("<6I", cmd, length, 24, 0, 0, 0) + name + bytes(length - 24 - len(name))

    def thin(cpu, exported):
        offsets, table = strings(["_" + name for name in exported])
        symbols = b"".join(struct.pack("<IBBHQ", offset, 0x0F, 1, 0, 0) for offset in offsets)
        commands = dylib(0xC, "/usr/lib/libSystem.B.dylib") + dylib(0xD, "@rpath/libcouch_host.dylib")
        signed = mode != "unsigned"
        symbols_at = 32 + len(commands) + 24 + (16 if signed else 0)
        strings_at = symbols_at + len(symbols)
        commands += struct.pack("<6I", 0x2, 24, symbols_at, len(offsets), strings_at, len(table))
        if signed:
            commands += struct.pack("<4I", 0x1D, 16, strings_at + len(table), 8)
        count = 4 if signed else 3
        subtype = 0 if cpu == 0x0100000C else 3
        header = struct.pack("<8I", 0xFEEDFACF, cpu, subtype, 6, count, len(commands), 0, 0)
        return header + commands + symbols + table + b"signed!!"

    cpus = [0x0100000C] if mode in ("one-arch", "wrong-arch") else [0x0100000C, 0x01000007]
    entries, payload, offset = [], bytearray(), 8 + 20 * len(cpus)
    for cpu in cpus:
        short = mode == "x86_64-missing-export" and cpu == 0x01000007
        image = thin(cpu, names[1:] if short else names)
        entries.append(struct.pack(">5I", cpu, 0 if cpu == 0x0100000C else 3, offset, len(image), 0))
        payload += image
        offset += len(image)
    return struct.pack(">2I", 0xCAFEBABE, len(cpus)) + b"".join(entries) + bytes(payload)


LIBRARIES = {"linux": "libcouch_host.so", "windows": "couch_host.dll", "macos": "libcouch_host.dylib"}

if __name__ == "__main__":
    system, out = sys.argv[1], Path(sys.argv[2])
    mode = sys.argv[3] if len(sys.argv) > 3 else "valid"
    names = EXPORTS[1:] if mode == "missing-export" else EXPORTS
    data = (macho(names, mode) if system == "macos"
            else {"linux": elf, "windows": pe}[system](names, mode == "wrong-arch"))
    out.mkdir(parents=True, exist_ok=True)
    (out / LIBRARIES[system]).write_bytes(data)
