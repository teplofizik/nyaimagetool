#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/f2fs/f2fs-rollforward-dirty.img.gz from the
clean NyaFsTests/Fixtures/f2fs/f2fs-base.img.gz 64 MiB F2FS writer image.

The base volume is clean (checkpoint CP_UMOUNT_FLAG set) with /hello.txt
("hello f2fs base", data block 4097, nid 4) and /other.txt ("second f2fs
file", data block 4098, nid 5). The generator simulates a crash after fsync:
  * clears CP_UMOUNT_FLAG (sets CP_CRC_RECOVERY_FLAG) and recomputes checkpoint
    CRCs, updating existing node footers to the matching (crc<<32)|version;
  * writes new data blocks in the warm-data current segment (after its
    cur_data_blkoff): block 4608 for the updated /hello.txt and block 4609
    for a new file /new.txt; both contain 15 bytes;
  * builds two fsync-marked node blocks in the warm-node current segment
    starting at cur_node_segno/WARM_NODE + cur_node_blkoff:
      - block 6144: new inode nid 4 for /hello.txt (i_addr[0] -> 4608),
        footer flag FSYNC_MARK, next_blkaddr = 6145;
      - block 6145: new inode nid 6 for /new.txt (i_addr[0] -> 4609,
        i_pino = root ino 3, i_name = "new.txt", size 15), footer flag
        FSYNC_MARK | DENTRY_MARK, next_blkaddr = 0;
  * leaves the committed inode/data blocks and checkpoint counts untouched.

Expected roll-forward result: /hello.txt = "F2FS REPLAYED!!",
/new.txt = "F2FS NEW FILE!!", /other.txt unchanged.

Usage (from repo root):
    python3 tools/make_f2fs_rollforward_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'f2fs', 'f2fs-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'f2fs', 'f2fs-rollforward-dirty.img.gz')

F2FS_MAGIC = 0xF2F52010
FOOTER_OFF = 0xFE8
FOOTER_SIZE = 24
FSYNC_BIT_SHIFT = 1
DENT_BIT_SHIFT = 2
CP_UMOUNT_FLAG = 0x1
CP_CRC_RECOVERY_FLAG = 0x40
INODE_ADDR_OFF = 0x168
INODE_PINO_OFF = 0x54
INODE_NAMELEN_OFF = 0x58
INODE_NAME_OFF = 0x5C
NATS_PER_BLOCK = 455

HELLO_NAME = b'hello.txt'
OTHER_NAME = b'other.txt'
NEW_NAME = b'new.txt'


def u16(d, o):
    return struct.unpack_from('<H', d, o)[0]


def u32(d, o):
    return struct.unpack_from('<I', d, o)[0]


def u64(d, o):
    return struct.unpack_from('<Q', d, o)[0]


def put16(d, o, v):
    struct.pack_into('<H', d, o, v & 0xFFFF)


def put32(d, o, v):
    struct.pack_into('<I', d, o, v & 0xFFFFFFFF)


def put64(d, o, v):
    struct.pack_into('<Q', d, o, v & 0xFFFFFFFFFFFFFFFF)


def f2fs_crc(crc, data):
    for b in data:
        crc ^= b
        for _ in range(8):
            crc = ((crc >> 1) ^ 0xEDB88320) if (crc & 1) else (crc >> 1)
    return crc & 0xFFFFFFFF


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    sb = 1024
    if u32(data, sb) != F2FS_MAGIC:
        raise RuntimeError('bad F2FS magic in base')
    bs = 1 << u32(data, sb + 0x10)
    bps = 1 << u32(data, sb + 0x14)
    if bs != 4096 or bps != 512:
        raise RuntimeError('unexpected F2FS block/segment geometry')
    main_blk = u32(data, sb + 0x5C)
    root_ino = u32(data, sb + 0x60)
    cp_base = u32(data, sb + 0x4C)
    nat_blk = u32(data, sb + 0x54)
    seg_count_main = u32(data, sb + 0x44)
    block_count = u64(data, sb + 0x24)

    # Select the newer checkpoint pack.
    packs = []
    for pack in (cp_base, cp_base + bps):
        off = pack * bs
        ver = u64(data, off)
        flags = u32(data, off + 0x84)
        packs.append((ver, pack, off))
    packs.sort()
    chosen_ver, chosen_pack, chosen_off = packs[-1]
    if (u32(data, chosen_off + 0x84) & CP_UMOUNT_FLAG) == 0:
        raise RuntimeError('base checkpoint is not clean')

    next_free_nid = u32(data, chosen_off + 0x98)
    warm_data_seg = u32(data, chosen_off + 0x54 + 4)
    warm_data_blkoff = u16(data, chosen_off + 0x74 + 2)
    warm_node_seg = u32(data, chosen_off + 0x24 + 4)
    warm_node_blkoff = u16(data, chosen_off + 0x44 + 2)

    def nat_lookup(nid):
        bo = nid // NATS_PER_BLOCK
        blk = nat_blk + (bo // bps) * (2 * bps) + (bo % bps)
        e = blk * bs + (nid % NATS_PER_BLOCK) * 9
        return u32(data, e + 5), u32(data, e + 1)

    def find_inode(name):
        found = []
        for nid in range(1, next_free_nid):
            blk, ino = nat_lookup(nid)
            if ino != nid or blk < main_blk or blk >= block_count:
                continue
            off = blk * bs
            nlen = u32(data, off + INODE_NAMELEN_OFF)
            if nlen != len(name):
                continue
            if bytes(data[off + INODE_NAME_OFF:off + INODE_NAME_OFF + nlen]) == name:
                found.append((nid, blk))
        if len(found) != 1:
            raise RuntimeError('unexpected inode candidates for %r: %r' % (name, found))
        return found[0]

    hello_nid, hello_blk = find_inode(HELLO_NAME)
    other_nid, other_blk = find_inode(OTHER_NAME)
    hello_data = u32(data, hello_blk * bs + INODE_ADDR_OFF)
    other_data = u32(data, other_blk * bs + INODE_ADDR_OFF)
    if bytes(data[hello_data * bs:hello_data * bs + 15]) != b'hello f2fs base':
        raise RuntimeError('unexpected /hello.txt data')
    if bytes(data[other_data * bs:other_data * bs + 16]) != b'second f2fs file':
        raise RuntimeError('unexpected /other.txt data')

    # New data blocks in the free part of the warm-data current segment.
    new_data_base = main_blk + warm_data_seg * bps + warm_data_blkoff
    new_hello_data = new_data_base
    new_file_data = new_data_base + 1
    # New fsync node blocks in the free part of the warm-node current segment.
    new_node_base = main_blk + warm_node_seg * bps + warm_node_blkoff
    new_hello_node = new_node_base
    new_file_node = new_node_base + 1
    if new_file_node >= main_blk + seg_count_main * bps:
        raise RuntimeError('free segment space is too small')
    for b in (new_hello_data, new_file_data, new_hello_node, new_file_node):
        if any(data[b * bs:(b + 1) * bs]):
            raise RuntimeError('target block %d is not free' % b)

    new_nid = next_free_nid
    hello_text = b'F2FS REPLAYED!!'
    new_text = b'F2FS NEW FILE!!'
    if len(hello_text) != 15 or len(new_text) != 15:
        raise RuntimeError('unexpected replacement lengths')
    data[new_hello_data * bs:(new_hello_data + 1) * bs] = b'\0' * bs
    data[new_hello_data * bs:new_hello_data * bs + 15] = hello_text
    data[new_file_data * bs:(new_file_data + 1) * bs] = b'\0' * bs
    data[new_file_data * bs:new_file_data * bs + 15] = new_text

    # Mark both checkpoint packs dirty (no CP_UMOUNT, CRC-based recovery) and
    # recompute their checksums.
    node_cp_ver = None
    for ver, pack, off in packs:
        put32(data, off + 0x84, CP_CRC_RECOVERY_FLAG)
        ckoff = u32(data, off + 0xA4)
        crc = f2fs_crc(F2FS_MAGIC, bytes(data[off:off + ckoff]))
        if ckoff < bs - 4:
            crc = f2fs_crc(crc, bytes(data[off + ckoff + 4:off + bs]))
        put32(data, off + ckoff, crc)
        if pack == chosen_pack:
            node_cp_ver = (crc << 32) | (ver & 0xFFFFFFFF)

    # Existing nodes must carry the new checkpoint version/CRC in their footer.
    for nid in range(1, next_free_nid):
        blk, ino = nat_lookup(nid)
        if blk >= main_blk and blk < block_count:
            put64(data, blk * bs + FOOTER_OFF + 12, node_cp_ver)

    # New /hello.txt inode (same nid/ino 4, new data block pointer).
    hello_inode = bytearray(data[hello_blk * bs:(hello_blk + 1) * bs])
    put32(hello_inode, INODE_ADDR_OFF, new_hello_data)
    put32(hello_inode, FOOTER_OFF + 0, hello_nid)
    put32(hello_inode, FOOTER_OFF + 4, hello_nid)
    put32(hello_inode, FOOTER_OFF + 8, 1 << FSYNC_BIT_SHIFT)
    put64(hello_inode, FOOTER_OFF + 12, node_cp_ver)
    put32(hello_inode, FOOTER_OFF + 20, new_file_node)
    data[new_hello_node * bs:(new_hello_node + 1) * bs] = hello_inode

    # New /new.txt inode (nid/ino = next free nid, dentry mark for recovery).
    new_inode = bytearray(data[hello_blk * bs:(hello_blk + 1) * bs])
    put32(new_inode, INODE_ADDR_OFF, new_file_data)
    put32(new_inode, INODE_PINO_OFF, root_ino)
    put32(new_inode, INODE_NAMELEN_OFF, len(NEW_NAME))
    new_inode[INODE_NAME_OFF:INODE_NAME_OFF + 255] = b'\0' * 255
    new_inode[INODE_NAME_OFF:INODE_NAME_OFF + len(NEW_NAME)] = NEW_NAME
    put32(new_inode, FOOTER_OFF + 0, new_nid)
    put32(new_inode, FOOTER_OFF + 4, new_nid)
    put32(new_inode, FOOTER_OFF + 8, (1 << FSYNC_BIT_SHIFT) | (1 << DENT_BIT_SHIFT))
    put64(new_inode, FOOTER_OFF + 12, node_cp_ver)
    put32(new_inode, FOOTER_OFF + 20, 0)
    data[new_file_node * bs:(new_file_node + 1) * bs] = new_inode

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('wrote', OUT, 'bytes', os.path.getsize(OUT))
    print('root ino', root_ino, 'hello nid/blk', hello_nid, hello_blk,
          'other nid/blk', other_nid, other_blk, 'new nid', new_nid)
    print('new hello data/node', new_hello_data, new_hello_node,
          'new file data/node', new_file_data, new_file_node,
          'cp version', chosen_ver, 'node cpver 0x%x' % node_cp_ver)


if __name__ == '__main__':
    main()
