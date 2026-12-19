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



VHD_BASE_UUID = uuid.UUID("11111111-2222-3333-4444-555555555555").bytes


def make_vhd_differencing(raw, parent_name="vhd-diff-base.vhd", block_size=1024 * 1024):
    uid = uuid.UUID("44444444-5555-4666-8777-888888888888").bytes
    footer = vhd_footer(4, len(raw), uid)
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
    h[40:56] = VHD_BASE_UUID
    name_bytes = parent_name.encode("utf-16-be")
    h[64:64 + len(name_bytes)] = name_bytes
    struct.pack_into(">I", h, 36, vhd_checksum(h, 36))
    out[512:1536] = h
    bat = bytearray(b"\xff" * bat_bytes)
    # Child block 0: sector bitmap marks only sector 0 present in the child.
    block = bytearray(raw[:block_size])
    block[0x100:0x105] = b"CHILD"
    sector = len(out) // 512
    struct.pack_into(">I", bat, 0, sector)
    bitmap = bytearray(bitmap_size)
    bitmap[0] = 0x01
    out.extend(bitmap)
    out.extend(block)
    out[table_offset:table_offset + bat_bytes] = bat
    out.extend(footer)
    return bytes(out)


def make_vmdk_child():
    # Outer descriptor is emitted separately; this is the sparse delta extent.
    sector = 512
    capacity = 8192
    granularity = 128
    num_gtes = 512
    grain_bytes = granularity * sector
    desc_offset = 1
    desc_size = 20
    gd_offset = desc_offset + desc_size
    gt_offset = gd_offset + 1
    gt_sectors = 4
    first_grain = ((gt_offset + gt_sectors + granularity - 1) // granularity) * granularity
    desc = (
        "# Disk DescriptorFile\n"
        "version=1\n"
        "CID=12345678\n"
        "parentCID=fffffffe\n"
        'parentFileNameHint="vmdk-parent-base.vmdk"\n'
        'createType="twoGbMaxExtentSparse"\n'
        "\n"
        "# Extent description\n"
        'RW 8192 SPARSE "vmdk-parent-child-sparse.vmdk"\n'
    ).encode("ascii")
    header = vmdk4_header(capacity, granularity, num_gtes, desc_offset, desc_size,
                          0, gd_offset, first_grain, 1, 1, 0)
    out = bytearray(first_grain * sector)
    out[0:len(header)] = header
    db = desc.ljust(desc_size * sector, b"\x00")
    out[desc_offset * sector:(desc_offset + desc_size) * sector] = db[:desc_size * sector]
    gd = struct.pack("<I", gt_offset)
    out[gd_offset * sector:gd_offset * sector + len(gd)] = gd
    gt = [0] * num_gtes
    gt[0] = first_grain
    gt_bytes = b"".join(struct.pack("<I", e) for e in gt)
    out[gt_offset * sector:gt_offset * sector + len(gt_bytes)] = gt_bytes
    grain = bytearray(b"\x00" * grain_bytes)
    # Base MBR is at grain 0; overlay changes boot-code bytes only.
    # Copy the minimal MBR sector from the pattern-independent raw below is done
    # in main by patching; here just reserve zeros and marker.
    grain[0x100:0x105] = b"CHILD"
    pos = first_grain * sector
    if len(out) < pos + grain_bytes:
        out.extend(b"\x00" * (pos + grain_bytes - len(out)))
    out[pos:pos + grain_bytes] = grain
    return bytes(out)


def make_vmdk_child_descriptor():
    return (
        "# Disk DescriptorFile\n"
        "version=1\n"
        "CID=12345678\n"
        "parentCID=fffffffe\n"
        'parentFileNameHint="vmdk-parent-base.vmdk"\n'
        'createType="twoGbMaxExtentSparse"\n'
        "\n"
        "# Extent description\n"
        'RW 8192 SPARSE "vmdk-parent-child-sparse.vmdk"\n'
    ).encode("ascii")


# ---- VHDX ----

CRC32C_TABLE = None


def crc32c(data):
    global CRC32C_TABLE
    if CRC32C_TABLE is None:
        tab = []
        for i in range(256):
            c = i
            for _ in range(8):
                c = (0x82F63B78 ^ (c >> 1)) if (c & 1) else (c >> 1)
            tab.append(c & 0xFFFFFFFF)
        CRC32C_TABLE = tab
    crc = 0xFFFFFFFF
    for b in data:
        crc = CRC32C_TABLE[(crc ^ b) & 0xFF] ^ (crc >> 8)
    return crc & 0xFFFFFFFF


VHDX_BAT_GUID = bytes.fromhex("6677c22d23f600429d64115e9bfd4a08")
VHDX_META_GUID = bytes.fromhex("06a27c8b90479a4bb8fe575f050f886e")
VHDX_FILE_PARAMS_GUID = bytes.fromhex("3767a1ca36fa434db3b633f0aa44e76b")
VHDX_VIRTSIZE_GUID = bytes.fromhex("2442a52f1bcd7648b2115dbed83bf4b8")
VHDX_PAGE83_GUID = bytes.fromhex("ab12cabee6b2234593efc309e000c746")
VHDX_PHYS_GUID = bytes.fromhex("c748a3cd5d4471449cc9e9885251c556")
VHDX_LOGICAL_GUID = bytes.fromhex("1dbf41816fa90947ba47f233a8faab5f")
VHDX_PARENT_GUID = bytes.fromhex("2d5fd3a80bb34d45abf7d3d84834ab0c")
VHDX_PARENT_TYPE_GUID = bytes.fromhex("b7ef4ab09ed1814ab78925b8e9445913")


def vhdx_header(sequence):
    h = bytearray(4096)
    h[0:4] = b"head"
    struct.pack_into("<Q", h, 8, sequence)
    # file/data/log GUIDs zero (log_guid zero -> no valid log)
    struct.pack_into("<H", h, 64, 0)
    struct.pack_into("<H", h, 66, 1)
    struct.pack_into("<I", h, 68, 1024 * 1024)
    struct.pack_into("<Q", h, 72, 1024 * 1024)
    struct.pack_into("<I", h, 4, crc32c(h))
    return bytes(h)


def vhdx_region_table():
    block = bytearray(65536)
    block[0:4] = b"regi"
    struct.pack_into("<I", block, 8, 2)
    entries = [
        (VHDX_BAT_GUID, 2 * 1024 * 1024, 1024 * 1024, 1),
        (VHDX_META_GUID, 3 * 1024 * 1024, 1024 * 1024, 1),
    ]
    for i, (guid, off, length, bits) in enumerate(entries):
        base = 16 + i * 32
        block[base:base + 16] = guid
        struct.pack_into("<Q", block, base + 16, off)
        struct.pack_into("<I", block, base + 24, length)
        struct.pack_into("<I", block, base + 28, bits)
    struct.pack_into("<I", block, 4, crc32c(block))
    return bytes(block)


def make_vhdx(raw, fixed=False, differencing=False):
    block_size = 1024 * 1024
    logical = 512
    physical = 512
    virtual_size = len(raw)
    data_blocks = (virtual_size + block_size - 1) // block_size

    # Header section (1 MiB) + log (1 MiB) + BAT (1 MiB) + metadata (1 MiB).
    out = bytearray(4 * 1024 * 1024)
    out[0:8] = b"vhdxfile"
    out[64 * 1024:64 * 1024 + 4096] = vhdx_header(1)
    out[128 * 1024:128 * 1024 + 4096] = vhdx_header(2)
    rt = vhdx_region_table()
    out[192 * 1024:256 * 1024] = rt
    out[256 * 1024:320 * 1024] = rt

    meta = bytearray(1024 * 1024)
    meta[0:8] = b"metadata"
    struct.pack_into("<H", meta, 8, 0)
    entry_guid_list = [
        (VHDX_FILE_PARAMS_GUID, 0x10000, 8),
        (VHDX_VIRTSIZE_GUID, 0x10010, 8),
        (VHDX_PAGE83_GUID, 0x10020, 16),
        (VHDX_LOGICAL_GUID, 0x10030, 4),
        (VHDX_PHYS_GUID, 0x10038, 4),
    ]
    if differencing:
        entry_guid_list.append((VHDX_PARENT_GUID, 0x10040, 0x80))
    struct.pack_into("<H", meta, 10, len(entry_guid_list))
    for i, (guid, item_off, item_len) in enumerate(entry_guid_list):
        base = 32 + i * 32
        meta[base:base + 16] = guid
        struct.pack_into("<I", meta, base + 16, item_off)
        struct.pack_into("<I", meta, base + 20, item_len)
        struct.pack_into("<I", meta, base + 24, 4)
    data_bits = (1 if fixed else 0) | (2 if differencing else 0)
    struct.pack_into("<II", meta, 0x10000, block_size, data_bits)
    struct.pack_into("<Q", meta, 0x10010, virtual_size)
    meta[0x10020:0x10030] = bytes.fromhex("11223344556677889900aabbccddeeff")
    struct.pack_into("<I", meta, 0x10030, logical)
    struct.pack_into("<I", meta, 0x10038, physical)
    if differencing:
        loc = 0x10040
        meta[loc:loc + 16] = VHDX_PARENT_TYPE_GUID
        struct.pack_into("<HH", meta, loc + 16, 0, 1)
        key = "relative_path".encode("utf-16-le")
        val = "vhdx-fixed-mbr.vhdx".encode("utf-16-le")
        key_off = 0x10100
        val_off = 0x10140
        meta[key_off:key_off + len(key)] = key
        meta[val_off:val_off + len(val)] = val
        struct.pack_into("<IIHH", meta, loc + 20, key_off, val_off, len(key), len(val))
    out[3 * 1024 * 1024:4 * 1024 * 1024] = meta

    bat_entries = []
    file_pos = 4 * 1024 * 1024
    for bi in range(data_blocks):
        block = raw[bi * block_size:(bi + 1) * block_size]
        if len(block) < block_size:
            block += b"\x00" * (block_size - len(block))
        if not any(block) and not fixed:
            bat_entries.append(2)  # PAYLOAD_BLOCK_ZERO
            continue
        this_pos = file_pos
        out.extend(block)
        file_pos += block_size
        bat_entries.append(this_pos | 6)  # FULLY_PRESENT
    for i, e in enumerate(bat_entries):
        struct.pack_into("<Q", out, 2 * 1024 * 1024 + i * 8, e)
    return bytes(out)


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
    emit("vhd-differencing-mbr.vhd", make_vhd_differencing(raw))
    child_desc = make_vmdk_child_descriptor()
    child_sparse = bytearray(make_vmdk_child())
    # The child grain 0 should contain the base MBR with modified boot bytes.
    sector = 512
    gran = 128
    first_grain = 128
    grain0 = bytearray(raw[:gran * sector])
    grain0[0x100:0x105] = b"CHILD"
    child_sparse[first_grain * sector:first_grain * sector + len(grain0)] = grain0
    emit("vmdk-parent-child.vmdk", child_desc)
    emit("vmdk-parent-child-sparse.vmdk", bytes(child_sparse))
    emit("vhdx-dynamic-mbr.vhdx", make_vhdx(raw, fixed=False))
    emit("vhdx-fixed-mbr.vhdx", make_vhdx(raw, fixed=True))
    emit("vhdx-differencing-mbr.vhdx", make_vhdx(raw, fixed=False, differencing=True))


if __name__ == "__main__":
    main()
