#!/usr/bin/env python3
"""Generate VHD, VDI and VMDK test fixtures (gzip-compressed).

All formats wrap the same small raw MBR disk:
- total 4 MiB (8192 sectors);
- MBR partition 1 at 1 MiB, 1 MiB size, type 0x83;
- deterministic sparse pattern in the partition data.
The writers are independent from the C# readers.
"""
import gzip
import os
import struct
import uuid
import zlib


ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_DIR = os.path.join(ROOT, "NyaFsTests", "Fixtures", "vmdisks")
TOTAL = 4 * 1024 * 1024
PART_START = 2048
PART_SECTORS = 2048
PART_SIZE = PART_SECTORS * 512


def pattern_byte(pos):
    # 512-byte patterned chunks every 16 KiB inside the partition.
    chunk, in_chunk = divmod(pos, 16384)
    if in_chunk < 512:
        return (in_chunk * 7 + chunk * 31 + 5) & 0xFF
    return 0


def make_raw():
    raw = bytearray(TOTAL)
    raw[446 + 4] = 0x83
    struct.pack_into("<II", raw, 446 + 8, PART_START, PART_SECTORS)
    raw[510:512] = b"\x55\xaa"
    base = PART_START * 512
    for i in range(PART_SIZE):
        raw[base + i] = pattern_byte(i)
    return bytes(raw)


# ---- VHD (Microsoft Virtual PC / Hyper-V) ----

def vhd_checksum(data, crc_off):
    s = 0
    for i, b in enumerate(data):
        if crc_off <= i < crc_off + 4:
            continue
        s = (s + b) & 0xFFFFFFFF
    return (~s) & 0xFFFFFFFF


def vhd_footer(disk_type, size, uid):
    f = bytearray(512)
    f[0:8] = b"conectix"
    struct.pack_into(">I", f, 8, 2)             # features
    struct.pack_into(">I", f, 12, 0x00010000)   # version
    struct.pack_into(">Q", f, 16, 512 if disk_type != 2 else 0xFFFFFFFFFFFFFFFF)
    struct.pack_into(">I", f, 24, 0)            # timestamp
    f[28:32] = b"win "                          # creator app: use current_size
    struct.pack_into(">H", f, 32, 5)
    struct.pack_into(">H", f, 34, 3)
    f[36:40] = b"Wi2k"
    struct.pack_into(">QQ", f, 40, size, size)
    struct.pack_into(">H", f, 56, 65535)
    f[58] = 16
    f[59] = 255
    struct.pack_into(">I", f, 60, disk_type)
    f[68:84] = uid
    struct.pack_into(">I", f, 64, vhd_checksum(f, 64))
    return bytes(f)


def make_vhd_fixed(raw):
    uid = uuid.UUID("11111111-2222-3333-4444-555555555555").bytes
    return raw + vhd_footer(2, len(raw), uid)


def make_vhd_dynamic(raw, block_size=1024 * 1024):
    uid = uuid.UUID("11111111-2222-3333-4444-555555555555").bytes
    footer = vhd_footer(3, len(raw), uid)
    num_blocks = (len(raw) + block_size - 1) // block_size
    bitmap_size = ((block_size // (8 * 512)) + 511) & ~511
    table_offset = 1536
    bat_bytes = ((num_blocks * 4 + 511) // 512) * 512
    data_start = table_offset + bat_bytes
    out = bytearray(data_start)
    out[0:512] = footer
    h = bytearray(1024)
    h[0:8] = b"cxsparse"
    struct.pack_into(">Q", h, 8, 0xFFFFFFFFFFFFFFFF)
    struct.pack_into(">Q", h, 16, table_offset)
    struct.pack_into(">I", h, 24, 0x00010000)
    struct.pack_into(">I", h, 28, num_blocks)
    struct.pack_into(">I", h, 32, block_size)
    struct.pack_into(">I", h, 36, vhd_checksum(h, 36))
    out[512:1536] = h
    bat = bytearray(b"\xff" * bat_bytes)
    for bi in range(num_blocks):
        block = raw[bi * block_size:(bi + 1) * block_size]
        if len(block) < block_size:
            block += b"\x00" * (block_size - len(block))
        if not any(block):
            continue
        sector = len(out) // 512
        struct.pack_into(">I", bat, bi * 4, sector)
        out.extend(b"\xff" * bitmap_size)
        out.extend(block)
    out[table_offset:table_offset + bat_bytes] = bat
    out.extend(footer)
    return bytes(out)


# ---- VirtualBox VDI ----

def vdi_uuid(uid):
    return uuid.UUID(uid).bytes_le


def make_vdi(raw, image_type=1, block_size=1024 * 1024):
    blocks = (len(raw) + block_size - 1) // block_size
    bmap_size = ((blocks * 4 + 511) // 512) * 512
    offset_bmap = 512
    offset_data = offset_bmap + bmap_size
    bmap = [0xFFFFFFFF] * blocks
    data_blocks = bytearray()
    allocated = 0

    if image_type == 2:  # static / fixed layout
        for i in range(blocks):
            bmap[i] = i
            block = raw[i * block_size:(i + 1) * block_size]
            if len(block) < block_size:
                block += b"\x00" * (block_size - len(block))
            data_blocks.extend(block)
        allocated = blocks
    else:  # dynamic
        for i in range(blocks):
            block = raw[i * block_size:(i + 1) * block_size]
            if len(block) < block_size:
                block += b"\x00" * (block_size - len(block))
            if not any(block):
                continue
            bmap[i] = allocated
            data_blocks.extend(block)
            allocated += 1

    h = bytearray(512)
    h[0:0x40] = b"<<< QEMU VM Virtual Disk Image >>>\n".ljust(0x40, b"\x00")
    struct.pack_into("<I", h, 0x40, 0xBEDA107F)
    struct.pack_into("<I", h, 0x44, 0x00010001)
    struct.pack_into("<I", h, 0x48, 0x180)
    struct.pack_into("<I", h, 0x4C, image_type)
    struct.pack_into("<I", h, 0x50, 0)
    h[0x54:0x154] = b"NYAFS fixture".ljust(256, b"\x00")
    struct.pack_into("<I", h, 0x154, offset_bmap)
    struct.pack_into("<I", h, 0x158, offset_data)
    struct.pack_into("<I", h, 0x15C, 0)  # cylinders
    struct.pack_into("<I", h, 0x160, 0)  # heads
    struct.pack_into("<I", h, 0x164, 0)  # sectors
    struct.pack_into("<I", h, 0x168, 512)
    struct.pack_into("<I", h, 0x16C, 0)
    struct.pack_into("<Q", h, 0x170, len(raw))
    struct.pack_into("<I", h, 0x178, block_size)
    struct.pack_into("<I", h, 0x17C, 0)
    struct.pack_into("<I", h, 0x180, blocks)
    struct.pack_into("<I", h, 0x184, allocated)
    h[0x188:0x198] = vdi_uuid("22222222-3333-4444-5555-666666666666")
    out = bytearray(h)
    bmap_bytes = bytearray()
    for e in bmap:
        bmap_bytes.extend(struct.pack("<I", e))
    bmap_bytes.extend(b"\x00" * (bmap_size - len(bmap_bytes)))
    out.extend(bmap_bytes)
    out.extend(data_blocks)
    return bytes(out)


# ---- VMware VMDK ----

def raw_deflate(data):
    c = zlib.compressobj(level=9, wbits=-15)
    return c.compress(data) + c.flush()


def vmdk4_header(capacity, granularity, num_gtes, desc_offset, desc_size,
                 rgd_offset, gd_offset, grain_offset, version, flags,
                 compress_algorithm):
    h = bytearray(79)
    struct.pack_into(">I", h, 0, 0x4B444D56)  # KDMV
    struct.pack_into("<I", h, 4, version)
    struct.pack_into("<I", h, 8, flags)
    struct.pack_into("<Q", h, 12, capacity)
    struct.pack_into("<Q", h, 20, granularity)
    struct.pack_into("<Q", h, 28, desc_offset)
    struct.pack_into("<Q", h, 36, desc_size)
    struct.pack_into("<I", h, 44, num_gtes)
    struct.pack_into("<Q", h, 48, rgd_offset)
    struct.pack_into("<Q", h, 56, gd_offset)
    struct.pack_into("<Q", h, 64, grain_offset)
    h[72] = 0x00
    h[73:77] = b"\x0a\x20\x0d\x0a"
    struct.pack_into("<H", h, 77, compress_algorithm)
    return h


def make_vmdk_sparse(raw, compressed=False):
    sector = 512
    capacity = len(raw) // sector
    granularity = 128
    num_gtes = 512
    grain_bytes = granularity * sector
    l1_size = (capacity + num_gtes * granularity - 1) // (num_gtes * granularity)
    desc_offset = 1
    desc_size = 20
    gd_offset = desc_offset + desc_size
    gt_offset = gd_offset + ((l1_size * 4 + sector - 1) // sector)
    gt_sectors = (num_gtes * 4 + sector - 1) // sector
    first_grain = (gt_offset + gt_sectors + granularity - 1) // granularity * granularity
    # Use a compact start for streamOptimized compressed grains too.
    if compressed:
        first_grain = gt_offset + gt_sectors

    desc = (
        "# Disk DescriptorFile\n"
        "version=1\n"
        "CID=fffffffe\n"
        "parentCID=ffffffff\n"
        'createType="{}"\n'
        "\n"
        "# Extent description\n"
        "RW {} {}\n"
        "\n"
        'ddb.virtualHWVersion = "4"\n'
    ).format("streamOptimized" if compressed else "monolithicSparse", capacity,
             '"sparse.vmdk"' if False else "SPARSE \"sparse.vmdk\"")

    version = 3 if compressed else 1
    flags = (1 | (1 << 16) | (1 << 17)) if compressed else 1
    compress_alg = 1 if compressed else 0
    header = vmdk4_header(capacity, granularity, num_gtes, desc_offset, desc_size,
                          0, gd_offset, first_grain, version, flags, compress_alg)

    grains = (capacity + granularity - 1) // granularity
    gt = [0] * num_gtes
    out = bytearray(first_grain * sector)
    out[0:len(header)] = header
    desc_bytes = desc.encode("ascii").ljust(desc_size * sector, b"\x00")
    out[desc_offset * sector:(desc_offset + desc_size) * sector] = desc_bytes[:desc_size * sector]
    if compressed:
        next_sector = first_grain
        for gi in range(grains):
            block = raw[gi * grain_bytes:(gi + 1) * grain_bytes]
            if len(block) < grain_bytes:
                block += b"\x00" * (grain_bytes - len(block))
            if not any(block):
                continue
            blob = raw_deflate(block)
            marker = struct.pack("<QI", gi * granularity, len(blob)) + blob
            need = (len(marker) + sector - 1) // sector * sector
            if len(out) < next_sector * sector:
                out.extend(b"\x00" * (next_sector * sector - len(out)))
            pos = next_sector * sector
            out[pos:pos + len(marker)] = marker
            if len(out) < pos + need:
                out.extend(b"\x00" * (pos + need - len(out)))
            gt[gi] = next_sector
            next_sector += need // sector
    else:
        next_sector = first_grain
        for gi in range(grains):
            block = raw[gi * grain_bytes:(gi + 1) * grain_bytes]
            if len(block) < grain_bytes:
                block += b"\x00" * (grain_bytes - len(block))
            if not any(block):
                continue
            gt[gi] = next_sector
            pos = next_sector * sector
            if len(out) < pos + grain_bytes:
                out.extend(b"\x00" * (pos + grain_bytes - len(out)))
            out[pos:pos + grain_bytes] = block
            next_sector += granularity
    gd = bytearray()
    for i in range(l1_size):
        gd += struct.pack("<I", gt_offset)
    gt_bytes = b"".join(struct.pack("<I", e) for e in gt)
    out[gd_offset * sector:gd_offset * sector + len(gd)] = gd
    out[gt_offset * sector:gt_offset * sector + len(gt_bytes)] = gt_bytes
    return bytes(out)


def make_vmdk_descriptor(raw):
    half = len(raw) // 2
    flat_name = "vmdk-flat-descriptor-flat.vmdk"
    desc = (
        "# Disk DescriptorFile\n"
        "version=1\n"
        "CID=fffffffe\n"
        "parentCID=ffffffff\n"
        'createType="twoGbMaxExtentFlat"\n'
        "\n"
        "# Extent description\n"
        'RW {} FLAT "{}" 0\n'
        "RW {} ZERO\n"
        "\n"
        'ddb.virtualHWVersion = "4"\n'
    ).format(half // 512, flat_name, half // 512)
    return desc.encode("ascii"), raw[:half]


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    raw = make_raw()

    def emit(name, data):
        path = os.path.join(OUT_DIR, name + ".gz")
        with gzip.open(path, "wb", compresslevel=9) as f:
            f.write(data)
        print(name, len(data), "bytes, gz", os.path.getsize(path))

    emit("vhd-fixed-mbr.vhd", make_vhd_fixed(raw))
    emit("vhd-dynamic-mbr.vhd", make_vhd_dynamic(raw))
    emit("vdi-dynamic-mbr.vdi", make_vdi(raw, 1))
    emit("vdi-static-mbr.vdi", make_vdi(raw, 2))
    desc, flat = make_vmdk_descriptor(raw)
    emit("vmdk-flat-descriptor.vmdk", desc)
    emit("vmdk-flat-descriptor-flat.vmdk", flat)
    emit("vmdk-sparse-mbr.vmdk", make_vmdk_sparse(raw, False))
    emit("vmdk-stream-mbr.vmdk", make_vmdk_sparse(raw, True))


if __name__ == "__main__":
    main()
