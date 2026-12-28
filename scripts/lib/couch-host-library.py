#!/usr/bin/env python3
"""Check the shared host library of one system: its format and its exports, without that system's tools.

usage: couch-host-library.py linux|windows|macos FILE

The exports are the C ABI of godot-couch-client's host library (its host/scripts/build.sh names them).
"""

from importlib import import_module
from pathlib import Path
import struct
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
macos = import_module("render-capture-macos")

EXPORTS = frozenset("couch_host_" + name for name in (
    "abi_version", "acquire", "call", "free", "gdextension_init", "poll", "reason", "release",
    "start", "stop", "wait"))


def unpack(data, fmt, offset):
    return struct.unpack(fmt, macos.take(data, offset, struct.calcsize(fmt)))


def name_at(data, offset):
    end = data.find(b"\0", offset) if 0 <= offset < len(data) else -1
    if end < 0:
        raise ValueError("unterminated symbol name")
    return data[offset:end].decode("utf-8", "replace")


def elf_exports(data):
    if data[:6] != b"\x7fELF\x02\x01" or unpack(data, "<HH", 16) != (3, 62):
        raise ValueError("expected an x86-64 ELF shared object")
    table = unpack(data, "<Q", 0x28)[0]
    stride, count = unpack(data, "<HH", 0x3A)
    # name, type, flags, address, offset, size, link, info, alignment, entry size
    sections = [unpack(data, "<IIQQQQIIQQ", table + index * stride) for index in range(count)]
    names = set()
    for section in sections:
        if section[1] != 11:  # SHT_DYNSYM
            continue
        if section[6] >= len(sections):
            raise ValueError("dynamic symbol table without a string table")
        strings = sections[section[6]][4]
        for entry in range(section[4], section[4] + section[5], 24):
            name, info, _, defined_in = unpack(data, "<IBBH", entry)
            if defined_in and info >> 4 in (1, 2):  # defined, global or weak
                names.add(name_at(data, strings + name))
    return names


def pe_exports(data):
    if data[:2] != b"MZ":
        raise ValueError("expected a Windows x64 DLL")
    header = unpack(data, "<I", 0x3C)[0]
    signature, machine, section_count = unpack(data, "<4sHH", header)
    optional_size, characteristics = unpack(data, "<HH", header + 20)
    optional = header + 24
    if (signature != b"PE\0\0" or machine != 0x8664 or not characteristics & 0x2000
            or unpack(data, "<H", optional)[0] != 0x20B):
        raise ValueError("expected a Windows x64 DLL")
    # virtual size, virtual address, raw size, raw offset
    sections = [unpack(data, "<IIII", optional + optional_size + index * 40 + 8)
                for index in range(section_count)]

    def at(address):
        for _, start, size, offset in sections:
            if start <= address < start + size:
                return offset + address - start
        raise ValueError("export table points outside the sections")

    directory = unpack(data, "<I", optional + 112)[0]
    if not directory:
        return set()
    table = at(directory)
    count = unpack(data, "<I", table + 24)[0]
    names = at(unpack(data, "<I", table + 32)[0])
    return {name_at(data, at(unpack(data, "<I", names + index * 4)[0])) for index in range(count)}


def require(names, where):
    missing = sorted(EXPORTS - names)
    if missing:
        raise ValueError(f"{where}missing exports: {', '.join(missing)}")


def check(system, path):
    path = Path(path)
    if system == "macos":
        # Both architectures, each signed and importing system libraries only.
        macos.verify(path)
        for image in macos.slices(path.read_bytes()):
            require(image["exports"], f"{image['arch']}: ")
    else:
        require({"linux": elf_exports, "windows": pe_exports}[system](path.read_bytes()), "")


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[1] not in ("linux", "windows", "macos"):
        sys.exit("usage: couch-host-library.py linux|windows|macos FILE")
    try:
        check(sys.argv[1], sys.argv[2])
    except (OSError, ValueError, struct.error) as error:
        sys.exit(f"couch host library: {sys.argv[1]}: {error}")
