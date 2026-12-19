#!/usr/bin/env python3
"""Generate QCOW2 test fixtures from raw MBR/GPT disks with an ext4 partition.

The QCOW2 writer is intentionally independent from the C# reader:
- version 2 (MBR disk, raw-deflate compressed clusters + standard/unallocated)
- version 3 (GPT disk, zstd compressed clusters + standard/zero/unallocated)
Each fixture is gzip-compressed in NyaFsTests/Fixtures/qcow2/.
"""
import gzip
import os
import struct
import uuid
import zlib

try:
    import zstandard
except ImportError:
    zstandard = None


ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXT4_FIXTURE = os.path.join(ROOT, "NyaFsTests", "Fixtures", "ext4", "ext4-default.img.gz")
OUT_DIR = os.path.join(ROOT, "NyaFsTests", "Fixtures", "qcow2")
MAGIC = 0x514649FB
COMPRESSED_FLAG = 1 << 62


def gpt_guid_bytes(text):
    return uuid.UUID(text).bytes_le


def make_mbr_raw(ext4):
    total_sectors = 2048 + len(ext4) // 512
    raw = bytearray(total_sectors * 512)
    # Partition 1: Linux, start LBA 2048, 48 MiB.
    entry = 446
    raw[entry + 4] = 0x83
    struct.pack_into("<II", raw, entry + 8, 2048, len(ext4) // 512)
    raw[510:512] = b"\x55\xaa"
    raw[2048 * 512:2048 * 512 + len(ext4)] = ext4
    return raw


def make_gpt_raw(ext4):
    total_sectors = 102400  # 50 MiB
    raw = bytearray(total_sectors * 512)
    raw_bytes = total_sectors * 512

    entries = bytearray(128 * 128)
    type_guid = gpt_guid_bytes("0FC63DAF-8483-4772-8E79-3D69D8477DE4")
    part_guid = gpt_guid_bytes("11111111-2222-3333-4444-555555555555")
    disk_guid = gpt_guid_bytes("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")
    first = 2048
    last = first + len(ext4) // 512 - 1
    base = 0
    entries[base:base + 16] = type_guid
    entries[base + 16:base + 32] = part_guid
    struct.pack_into("<QQQ", entries, base + 32, first, last, 0)
    name = "rootfs".encode("utf-16-le")
    entries[base + 56:base + 56 + len(name)] = name
    entries_crc = zlib.crc32(entries) & 0xFFFFFFFF

    def make_hdr(current, alternate, entries_lba):
        h = bytearray(92)
        h[0:8] = b"EFI PART"
        struct.pack_into("<I", h, 8, 0x00010000)
        struct.pack_into("<I", h, 12, 92)
        struct.pack_into("<QQ", h, 24, current, alternate)
        struct.pack_into("<QQ", h, 40, 34, total_sectors - 34)
        h[56:72] = disk_guid
        struct.pack_into("<Q", h, 72, entries_lba)
        struct.pack_into("<II", h, 80, 128, 128)
        struct.pack_into("<I", h, 88, entries_crc)
        crc = zlib.crc32(h) & 0xFFFFFFFF
        struct.pack_into("<I", h, 16, crc)
        return h

    # Protective MBR.
    raw[446 + 4] = 0xEE
    struct.pack_into("<II", raw, 446 + 8, 1, min(total_sectors - 1, 0xFFFFFFFF))
    raw[510:512] = b"\x55\xaa"

    backup_lba = total_sectors - 1
    backup_entries_lba = backup_lba - 32
    raw[512:512 + 92] = make_hdr(1, backup_lba, 2)
    raw[2 * 512:2 * 512 + len(entries)] = entries
    raw[backup_entries_lba * 512:backup_entries_lba * 512 + len(entries)] = entries
    raw[backup_lba * 512:backup_lba * 512 + 92] = make_hdr(backup_lba, 1, backup_entries_lba)
    raw[2048 * 512:2048 * 512 + len(ext4)] = ext4
    return raw


def make_qcow2(raw, version, cluster_bits, use_zstd, extended_l2=False,
               backing_name=None, base_raw=None):
    cluster_size = 1 << cluster_bits
    l2_bits = cluster_bits - (4 if extended_l2 else 3)
    l2_entries = 1 << l2_bits
    virtual_size = len(raw)
    num_clusters = (virtual_size + cluster_size - 1) // cluster_size
    l1_size = max(1, (num_clusters + l2_entries - 1) // l2_entries)
    l1_clusters = (l1_size * 8 + cluster_size - 1) // cluster_size
    l2_count = min(l1_size, (num_clusters + l2_entries - 1) // l2_entries)
    meta_clusters = 1 + l1_clusters + l2_count

    zstd = zstandard.ZstdCompressor(level=3) if use_zstd else None
    standard_clusters = []
    compressed_data = {}
    zero_clusters = set()

    def raw_deflate(data):
        c = zlib.compressobj(level=9, wbits=-15)
        return c.compress(data) + c.flush()

    for g in range(num_clusters):
        start = g * cluster_size
        block = bytes(raw[start:start + cluster_size])
        if len(block) < cluster_size:
            block += b"\x00" * (cluster_size - len(block))
        unchanged = False
        if base_raw is not None:
            bstart = g * cluster_size
            base_block = bytes(base_raw[bstart:bstart + cluster_size])
            if len(base_block) < cluster_size:
                base_block += b"\x00" * (cluster_size - len(base_block))
            unchanged = (block == base_block)
        if unchanged:
            pass  # unallocated: fall back to backing file
        elif not any(block):
            zero_clusters.add(g)
        elif g % 8 == 0:
            standard_clusters.append(g)
        else:
            blob = zstd.compress(block) if use_zstd else raw_deflate(block)
            compressed_data[g] = blob

    comp_pos = meta_clusters * cluster_size
    compressed_entries = {}
    x = 62 - (cluster_bits - 8)
    max_add = (1 << (cluster_bits - 8)) - 1
    for g, blob in compressed_data.items():
        comp_pos = (comp_pos + 511) & ~511
        nb_sectors = (len(blob) + 511) // 512
        if nb_sectors - 1 > max_add:
            raise ValueError("compressed cluster too large for descriptor")
        compressed_entries[g] = (comp_pos, nb_sectors - 1, blob)
        comp_pos += nb_sectors * 512

    std_pos = ((comp_pos + cluster_size - 1) // cluster_size) * cluster_size
    standard_offsets = {}
    for g in standard_clusters:
        standard_offsets[g] = std_pos
        std_pos += cluster_size

    out = bytearray(max(std_pos, meta_clusters * cluster_size))
    l2_tables = [bytearray(cluster_size) for _ in range(l2_count)]
    sub_size = cluster_size // 32

    for g in range(num_clusters):
        block = bytes(raw[g * cluster_size:(g + 1) * cluster_size])
        if len(block) < cluster_size:
            block += b"\x00" * (cluster_size - len(block))
        if g in compressed_entries:
            coff, cadd, _ = compressed_entries[g]
            first = (coff & ((1 << x) - 1)) | (cadd << x) | COMPRESSED_FLAG
            bitmap = 0
        elif g in standard_offsets:
            first = standard_offsets[g] | (1 << 63)
            bitmap = 0
            if extended_l2:
                for sub in range(32):
                    part = block[sub * sub_size:(sub + 1) * sub_size]
                    if any(part):
                        bitmap |= 1 << sub
                    else:
                        bitmap |= 1 << (32 + sub)
        elif g in zero_clusters:
            if extended_l2:
                first = 0
                bitmap = 0xFFFFFFFF << 32
            else:
                first = 1 if version == 3 else 0
                bitmap = 0
        else:
            first = 0
            bitmap = 0
        l1_idx = g >> l2_bits
        l2_idx = g & (l2_entries - 1)
        if extended_l2:
            struct.pack_into(">QQ", l2_tables[l1_idx], l2_idx * 16, first, bitmap)
        else:
            struct.pack_into(">Q", l2_tables[l1_idx], l2_idx * 8, first)

    l1_offset = 1 * cluster_size
    for idx in range(l2_count):
        l2_host = (2 + idx) * cluster_size
        struct.pack_into(">Q", out, l1_offset + idx * 8, l2_host | (1 << 63))
        out[l2_host:l2_host + cluster_size] = l2_tables[idx]
    for g, (coff, cadd, blob) in compressed_entries.items():
        out[coff:coff + len(blob)] = blob
    for g, off in standard_offsets.items():
        start = g * cluster_size
        out[off:off + cluster_size] = raw[start:start + cluster_size]

    backing_offset = 0
    backing_size = 0
    if backing_name:
        name_bytes = backing_name.encode("utf-8")
        backing_offset = len(out)
        backing_size = len(name_bytes)
        out.extend(name_bytes)

    is_v3 = version == 3
    header_len = 112 if (is_v3 and use_zstd) else (104 if is_v3 else 72)
    hdr = bytearray(header_len)
    struct.pack_into(">I", hdr, 0, MAGIC)
    struct.pack_into(">I", hdr, 4, version)
    struct.pack_into(">Q", hdr, 8, backing_offset)
    struct.pack_into(">I", hdr, 16, backing_size)
    struct.pack_into(">I", hdr, 20, cluster_bits)
    struct.pack_into(">Q", hdr, 24, virtual_size)
    struct.pack_into(">I", hdr, 32, 0)
    struct.pack_into(">I", hdr, 36, l1_size)
    struct.pack_into(">Q", hdr, 40, l1_offset)
    struct.pack_into(">Q", hdr, 48, 0)
    struct.pack_into(">I", hdr, 56, 0)
    struct.pack_into(">I", hdr, 60, 0)
    struct.pack_into(">Q", hdr, 64, 0)
    if is_v3:
        incompat = (1 << 3) if use_zstd else 0
        if extended_l2:
            incompat |= (1 << 4)
        struct.pack_into(">Q", hdr, 72, incompat)
        struct.pack_into(">Q", hdr, 80, 0)
        struct.pack_into(">Q", hdr, 88, 0)
        struct.pack_into(">I", hdr, 96, 4)
        struct.pack_into(">I", hdr, 100, header_len)
        if use_zstd:
            hdr[104] = 1
    out[0:header_len] = hdr
    return bytes(out)

def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    with gzip.open(EXT4_FIXTURE, "rb") as f:
        ext4 = f.read()
    if len(ext4) != 48 * 1024 * 1024:
        raise SystemExit("unexpected ext4 fixture size")

    mbr = make_mbr_raw(ext4)
    gpt = make_gpt_raw(ext4)

    ext = bytearray(mbr)
    ext.extend(b"\x00" * (1024 * 1024))
    marker = bytes((i * 5 + 1) & 0xFF for i in range(1024))
    ext[len(mbr):len(mbr) + len(marker)] = marker
    overlay = bytearray(ext)
    overlay[0x100:0x108] = b"OVERLAY1"
    overlay[len(mbr):len(mbr) + len(marker)] = b"\x00" * len(marker)

    fixtures = [
        ("qcow2-v2-mbr-ext4.qcow2.gz", make_qcow2(mbr, 2, 16, False)),
        ("qcow2-v3-gpt-ext4-zstd.qcow2.gz", make_qcow2(gpt, 3, 16, True)),
        ("qcow2-v3-extended-l2-mbr-ext4.qcow2.gz", make_qcow2(mbr, 3, 16, True, extended_l2=True)),
        ("qcow2-backing-base.qcow2.gz", make_qcow2(ext, 3, 16, True)),
        ("qcow2-backing-overlay.qcow2.gz", make_qcow2(overlay, 3, 16, True,
                                                       backing_name="qcow2-backing-base.qcow2",
                                                       base_raw=ext)),
    ]
    for name, data in fixtures:
        path = os.path.join(OUT_DIR, name)
        with gzip.open(path, "wb", compresslevel=9) as f:
            f.write(data)
        print(name, "qcow2", len(data), "bytes, gz", os.path.getsize(path))


if __name__ == "__main__":
    main()
