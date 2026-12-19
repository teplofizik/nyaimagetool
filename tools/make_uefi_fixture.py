#!/usr/bin/env python3
"""Generate a UEFI PI Firmware Volume fixture for NyaFsUefi tests.

The fixture has two firmware volumes:
- FV0 (FFS2): PE32/UI/VERSION/DEPEX/RAW sections, raw FFS file,
  uncompressed compression section with nested sections, GUID-defined LZMA
  section with nested sections, embedded firmware volume image section and an
  unsupported Tiano compression section;
- FV1 (FFS3): a large FFS file (extended 64-bit size header, 32-byte header).
"""
import gzip
import lzma
import os
import struct
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_DIR = os.path.join(ROOT, "NyaFsTests", "Fixtures", "uefi")
FFS2 = "8c8ce578-8a3d-4f1c-9935-896185c32dd3"
FFS3 = "5473c07a-3dcb-4dca-bd6f-1e9689e7349a"
LZMA_GUID = "ee4e5898-3914-4259-9d6e-dc7bd79403cf"
TIANO_GUID = "a31280ad-481e-4196-95be-8c57e4c9fb78"


def guid_bytes(text):
    return uuid.UUID(text).bytes_le


def align(value, boundary, fill=b"\x00"):
    rem = value % boundary
    return b"" if rem == 0 else fill * (boundary - rem)


def section(stype, body):
    total = 4 + len(body)
    if total >= 0xFFFFFF:
        return struct.pack("<I", 0xFFFFFF | (stype << 24)) + struct.pack("<I", 8 + len(body)) + body
    return struct.pack("<I", total | (stype << 24)) + body


def sections_blob(sections):
    out = bytearray()
    for s in sections:
        out.extend(s)
        out.extend(align(len(out), 4))
    return bytes(out)


def ui_section(name):
    return section(0x15, (name + "\x00").encode("utf-16le"))


def version_section(build, text):
    return section(0x14, struct.pack("<H", build) + (text + "\x00").encode("utf-16le"))


def raw_section(data):
    return section(0x19, data)


def pe32_section(data):
    return section(0x10, data)


def compression_section(comp_type, data, uncompressed_length=None):
    if uncompressed_length is None:
        uncompressed_length = len(data)
    return section(0x01, struct.pack("<IB", uncompressed_length, comp_type) + data)


def guided_section(guid, data, attrs=0x01, data_offset=0x18):
    body = guid_bytes(guid) + struct.pack("<HH", data_offset, attrs) + data
    return section(0x02, body)


def ff_file(name_guid, ftype, data, attributes=0x00, large=False, state=0xF8):
    guid = guid_bytes(name_guid)
    if large:
        size = 32 + len(data)
        hdr = bytearray(guid + b"\xAA\xAA" + struct.pack("<BB3sB", ftype, attributes | 0x01, b"\x00\x00\x00", state))
        hdr.extend(struct.pack("<Q", size))
    else:
        size = 24 + len(data)
        hdr = bytearray(guid + b"\xAA\xAA" + struct.pack("<BB", ftype, attributes) +
                        bytes((size & 0xFF, (size >> 8) & 0xFF, (size >> 16) & 0xFF)) +
                        bytes((state,)))
    # Validity checksum: sum of header bytes (with header checksum byte zeroed) plus
    # header checksum = 0.
    hdr[16] = 0
    hdr[16] = (-(sum(hdr[:24]))) & 0xFF
    return bytes(hdr) + data


def make_volume(fs_guid, files):
    body = bytearray()
    for f in files:
        body.extend(f)
        body.extend(align(len(body), 8, b"\xFF"))
    length = 0x48 + len(body)
    length = (length + 7) & ~7
    data = bytearray(length)
    data[0:16] = b"\x00" * 16
    data[0x10:0x20] = guid_bytes(fs_guid)
    struct.pack_into("<Q", data, 0x20, length)
    data[0x28:0x2C] = b"_FVH"
    struct.pack_into("<I", data, 0x2C, 0x0004FEFF)
    struct.pack_into("<H", data, 0x30, 0x48)
    struct.pack_into("<H", data, 0x32, 0)
    struct.pack_into("<H", data, 0x34, 0)
    data[0x36] = 0
    data[0x37] = 2
    struct.pack_into("<II", data, 0x38, 1, length)
    struct.pack_into("<II", data, 0x40, 0, 0)
    words = struct.unpack_from("<%dH" % (0x48 // 2), data, 0)
    checksum = (-sum(words)) & 0xFFFF
    struct.pack_into("<H", data, 0x32, checksum)
    data[0x48:0x48 + len(body)] = body
    data[0x48 + len(body):] = b"\xFF" * (length - 0x48 - len(body))
    return bytes(data)


def make_embedded_volume():
    payload = b"EMBEDDED-FV-DATA"
    inner_secs = sections_blob([ui_section("EmbeddedFile"), raw_section(payload)])
    f = ff_file("66666666-6666-6666-6666-666666666666", 0x07, inner_secs)
    return make_volume(FFS2, [f]), payload


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    embedded_fv, embedded_payload = make_embedded_volume()

    driver_sections = sections_blob([
        pe32_section(b"MZ" + b"PE32-PAYLOAD-TEST" + bytes(range(48))),
        ui_section("TestDriver"),
        version_section(42, "1.2.3"),
        section(0x13, bytes((2, 1, 3))),
        raw_section(b"DRIVER-RAW-SECTION"),
    ])
    f_driver = ff_file("11111111-1111-1111-1111-111111111111", 0x07, driver_sections)

    f_raw = ff_file("22222222-2222-2222-2222-222222222222", 0x01, b"RAW-FILE-DATA-1234")

    compressed_inner = sections_blob([ui_section("CompressedUi"), raw_section(b"UNCOMPRESSED-SECTION-DATA")])
    f_comp = ff_file("33333333-3333-3333-3333-333333333333", 0x02,
                     compression_section(0x00, compressed_inner, len(compressed_inner)))

    lzma_inner = sections_blob([
        pe32_section(b"MZ" + b"LZMA-PE32-PAYLOAD" + bytes(range(24))),
        ui_section("LzmaDriver"),
        raw_section(b"LZMA-RAW-DATA"),
    ])
    lzma_stream = bytearray(lzma.compress(lzma_inner, format=lzma.FORMAT_ALONE))
    # EDK2 stores the real uncompressed size in the 13-byte LZMA-alone header;
    # Python's FORMAT_ALONE writes 0xFFFFFFFFFFFFFFFF for streaming output.
    struct.pack_into("<Q", lzma_stream, 5, len(lzma_inner))
    f_lzma = ff_file("44444444-4444-4444-4444-444444444444", 0x02,
                     guided_section(LZMA_GUID, bytes(lzma_stream)))

    f_fv = ff_file("55555555-5555-5555-5555-555555555555", 0x0B,
                   section(0x17, embedded_fv))

    unsupported_payload = b"TIANO-COMPRESSED-BYTES"
    tiano_inner = sections_blob([ui_section("Hidden"), raw_section(b"HIDDEN-TIANO-DATA")])
    f_tiano = ff_file("77777777-7777-7777-7777-777777777777", 0x02,
                      compression_section(0x01, unsupported_payload))

    fv0 = make_volume(FFS2, [f_driver, f_raw, f_comp, f_lzma, f_fv, f_tiano])

    large_sections = sections_blob([ui_section("LargeFile"), raw_section(b"LARGE-FFS3-FILE-DATA")])
    f_large = ff_file("88888888-8888-8888-8888-888888888888", 0x07, large_sections, large=True)
    fv1 = make_volume(FFS3, [f_large])

    image = bytearray(fv0)
    image.extend(align(len(image), 8))
    image.extend(fv1)
    out = os.path.join(OUT_DIR, "uefi-test.fd.gz")
    with gzip.open(out, "wb", compresslevel=9) as f:
        f.write(image)
    print("uefi-test.fd:", len(image), "bytes; fv0:", len(fv0), "fv1:", len(fv1),
          "embedded:", len(embedded_fv), "gz:", os.path.getsize(out))


if __name__ == "__main__":
    main()
