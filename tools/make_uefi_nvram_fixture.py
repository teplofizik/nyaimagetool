#!/usr/bin/env python3
"""Generate the synthetic UEFI NVRAM variable store (NVAR) fixture.

Layout follows uefi-firmware-parser's NVARVariable/NVARVariableStore:
sequential "NVAR" records with 10-byte header, optional GUID (bit 0x04),
UTF-16LE (or DESC_ASCII bit 0x02) NUL-terminated name, data, then 0xFF
free space. The data-only record (bit 0x08) has no name.

Output: NyaFsTests/Fixtures/uefi/uefi-nvram.fd.gz (4096 bytes raw, gzip mtime=0).
"""
import gzip
import os
import struct
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "NyaFsTests", "Fixtures", "uefi", "uefi-nvram.fd.gz")

ATTR_RT = 0x01
ATTR_ASCII = 0x02
ATTR_GUID = 0x04
ATTR_DATA = 0x08
ATTR_VALID = 0x80

EFI_GLOBAL = "8be4df61-93ca-11d2-aa0d-00e098032b8c"
APPLE_BOOT = "4d1ede05-38c7-4a6a-9cc6-4bcca8b38c14"
FREEFORM = "11111111-2222-3333-4444-555555555555"


def guid_bytes(text):
    return uuid.UUID(text).bytes_le


def nvar(attrs, guid, name, data, ascii_name=None, reserved=b"\x00\x00\x00"):
    body = bytearray()
    if attrs & ATTR_GUID:
        body.extend(guid_bytes(guid))
    else:
        body.extend(b"\x00")
    data_only = bool(attrs & ATTR_DATA)
    if not data_only:
        if ascii_name is not None:
            body.extend(ascii_name.encode("ascii") + b"\x00")
        else:
            body.extend(name.encode("utf-16le") + b"\x00\x00")
    body.extend(data)
    total = 10 + len(body)
    if total > 0xFFFF:
        raise ValueError("NVAR record too large")
    hdr = b"NVAR" + struct.pack("<H", total) + reserved + bytes([attrs])
    return bytes(hdr + body)


def build():
    raw = bytearray()
    raw += nvar(ATTR_VALID | ATTR_GUID | ATTR_RT, EFI_GLOBAL, "BootOrder",
                bytes([1, 0, 2, 0]))
    raw += nvar(ATTR_VALID | ATTR_GUID | ATTR_ASCII | ATTR_RT, EFI_GLOBAL,
                "", bytes([0]), ascii_name="SetupMode")
    raw += nvar(ATTR_VALID | ATTR_GUID | ATTR_RT, EFI_GLOBAL, "Lang", b"")
    raw += nvar(ATTR_VALID | ATTR_GUID, APPLE_BOOT, "BootOrder",
                b"SECOND")
    raw += nvar(ATTR_VALID | ATTR_GUID | ATTR_DATA, FREEFORM, None,
                b"DATA-ONLY-RECORD")
    raw += nvar(ATTR_VALID | ATTR_RT, EFI_GLOBAL, "NoGuidVar", b"NO-GUID")
    if len(raw) > 4096:
        raise ValueError("fixture does not fit")
    raw += b"\xFF" * (4096 - len(raw))
    return bytes(raw)


def main():
    raw = build()
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "wb") as f:
        with gzip.GzipFile(fileobj=f, mode="wb", mtime=0) as gz:
            gz.write(raw)
    print("wrote %s (%d raw bytes, fixture %d bytes)" %
          (OUT, len(raw), os.path.getsize(OUT)))


if __name__ == "__main__":
    main()
