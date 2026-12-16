#!/usr/bin/env python3
"""Generate synthetic UEFI capsule fixtures for NyaFsUefi capsule tests.

Creates:
- fmp-capsule.cap.gz: FMP capsule with one embedded driver and two payload
  items. Item 1 has the authentication wrapper, MSS1 FMP payload header and a
  nested UEFI firmware volume (Fixtures/uefi/uefi-test.fd.gz). Item 2 is a raw
  payload without wrappers.
- ux-capsule.cap.gz: Windows UX display capsule.
- generic-capsule.cap.gz: generic capsule with a plain payload.

Header sizes use 32 bytes (EDK2 GenerateCapsule style) and 28 bytes (UEFI spec
EFI_CAPSULE_HEADER size) to exercise both.
"""
import gzip
import os
import struct
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_DIR = os.path.join(ROOT, "NyaFsTests", "Fixtures", "ueficapsule")
UEFI_FIXTURE = os.path.join(ROOT, "NyaFsTests", "Fixtures", "uefi", "uefi-test.fd.gz")

FMP_GUID = "6dcbd5ed-e82d-4c44-bda1-7194199ad92a"
UX_GUID = "3b8c8162-188c-46a4-aec9-be43f1d65697"
GENERIC_GUID = "3b6686bd-0d76-4030-b70e-b5519e2fc5a0"
PKCS7_GUID = "4aafd29d-68df-49ee-8aa9-347d375665a7"


def guid_bytes(text):
    return uuid.UUID(text).bytes_le


def make_capsule(guid, header_size, flags, payload):
    total = header_size + len(payload)
    buf = bytearray(total)
    buf[0:16] = guid_bytes(guid)
    struct.pack_into("<III", buf, 16, header_size, flags, total)
    buf[header_size:header_size + len(payload)] = payload
    return bytes(buf)


def fmp_image_header(type_guid, image_index, image_size, vendor_size, support,
                     hardware=0):
    return struct.pack("<I16sB3BIIQQ", 3, guid_bytes(type_guid), image_index,
                       0, 0, 0, image_size, vendor_size, hardware, support)


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    with gzip.open(UEFI_FIXTURE, "rb") as f:
        inner_fv = f.read()

    driver = b"EMBEDDED-DRIVER-TEST"

    mss1_header = struct.pack("<4sIII", b"MSS1", 16, 0x01020304, 0x00000100)
    fmp_payload = mss1_header + inner_fv
    cert_data = bytes((i * 7 + 3) & 0xFF for i in range(32))
    dw_length = 24 + len(cert_data)
    auth_header = (struct.pack("<QIHH", 0x1122334455667788, dw_length, 0x0200, 0x0EF1) +
                   guid_bytes(PKCS7_GUID) + cert_data)
    item1_image = auth_header + fmp_payload
    item1_vendor = b"VENDOR-CODE"
    item1 = (fmp_image_header("aaaaaaaa-1111-2222-3333-444444444444", 1,
                              len(item1_image), len(item1_vendor), 0x1) +
             item1_image + item1_vendor)

    item2_data = b"SECOND-PAYLOAD-DATA"
    item2 = (fmp_image_header("bbbbbbbb-2222-3333-4444-555555555555", 2,
                              len(item2_data), 0, 0, hardware=0x1234) +
             item2_data)

    fmp_header_size = 8 + 3 * 8
    off_driver = fmp_header_size
    off_item1 = off_driver + len(driver)
    off_item2 = off_item1 + len(item1)
    fmp = (struct.pack("<IHH", 1, 1, 2) +
           struct.pack("<QQQ", off_driver, off_item1, off_item2) +
           driver + item1 + item2)
    fmp_capsule = make_capsule(FMP_GUID, 32, 0x00010000, fmp)

    display = struct.pack("<BBBBIII", 1, 0, 0, 0, 0, 10, 20)
    display_image = b"BM" + b"UX-BMP-DATA"
    ux_capsule = make_capsule(UX_GUID, 28, 0, display + display_image)

    generic_capsule = make_capsule(GENERIC_GUID, 28, 0x00010000, b"GENERIC-CAPSULE-BODY")

    for name, data in [
        ("fmp-capsule.cap.gz", fmp_capsule),
        ("ux-capsule.cap.gz", ux_capsule),
        ("generic-capsule.cap.gz", generic_capsule),
    ]:
        path = os.path.join(OUT_DIR, name)
        with gzip.open(path, "wb", compresslevel=9) as f:
            f.write(data)
        print(name, len(data), "bytes; gz", os.path.getsize(path))


if __name__ == "__main__":
    main()
