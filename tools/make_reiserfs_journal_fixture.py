#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/reiserfs/reiserfs-journal-dirty.img.gz from the
clean NyaFsTests/Fixtures/reiserfs/reiserfs-journal-base.img.gz 64 MiB
ReiserFS 3.6 writer image.

The base contains /hello.bin (6000 bytes, first unformatted block 8211,
starting with "hello reiser3 base") and /other.bin (6000 bytes, first
unformatted block 8212, starting with "second reiser3 file"), plus the
standard 8192-block internal journal at blocks 18..8209 and its header at
block 8210.

The generator writes three journal transactions:
  * tx1 (committed, tid 10, mount 10, len offset 0): descriptor with
    realblock[0] = 8211, 4096-byte after-image block ("REISERFS REPLAYED!"),
    matching commit at offset 2;
  * tx2 (committed, tid 11, mount 10, offset 3): descriptor target 8212,
    after-image block ("OTHER REISER3 LOG!!"), commit at offset 5;
  * tx3 (uncommitted, tid 12, offset 6): descriptor target 8211 and data block
    at offset 7 without a valid commit at offset 8 (must be ignored).
The journal header (block 8210) is set to last_flush_trans_id = 9,
first_unflushed_offset = 0, mount_id = 10; superblock s_umount_state is set
to 2 (not cleanly unmounted). Committed file blocks on disk are unchanged.

Expected replay result: both files' first blocks updated, rest of each
6000-byte file unchanged.

Usage (from repo root):
    python3 tools/make_reiserfs_journal_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'reiserfs', 'reiserfs-journal-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'reiserfs', 'reiserfs-journal-dirty.img.gz')

BLOCK = 4096
SB = 64 * 1024
DESC_MAGIC = b'ReIsErLB'
HELLO_MARK = b'hello reiser3 base'
OTHER_MARK = b'second reiser3 file'
NEW_HELLO = b'REISERFS REPLAYED!'
NEW_OTHER = b'OTHER REISER3 LOG!!'


def leave32(d, o, v):
    struct.pack_into('<I', d, o, v & 0xFFFFFFFF)


def leave16(d, o, v):
    struct.pack_into('<H', d, o, v & 0xFFFF)


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    if data[SB + 52:SB + 61] != b'ReIsEr2Fs':
        raise RuntimeError('bad ReiserFS magic in base')
    block = struct.unpack_from('<H', data, SB + 44)[0]
    if block != BLOCK:
        raise RuntimeError('unexpected block size')
    total_blocks = struct.unpack_from('<I', data, SB + 0)[0]
    j_first = struct.unpack_from('<I', data, SB + 12)[0]
    j_dev = struct.unpack_from('<I', data, SB + 16)[0]
    j_size = struct.unpack_from('<I', data, SB + 20)[0]
    j_tmax = struct.unpack_from('<I', data, SB + 24)[0]
    j_magic = struct.unpack_from('<I', data, SB + 28)[0]
    if j_dev != 0 or j_first != 18 or j_size != 8192 or j_tmax < 2:
        raise RuntimeError('unexpected journal parameters')

    hello_off = data.find(HELLO_MARK)
    other_off = data.find(OTHER_MARK)
    if hello_off < 0 or other_off < 0 or hello_off % BLOCK or other_off % BLOCK:
        raise RuntimeError('file markers not found at block starts')
    hello_blk = hello_off // BLOCK
    other_blk = other_off // BLOCK
    if len(NEW_HELLO) != len(HELLO_MARK) or len(NEW_OTHER) != len(OTHER_MARK):
        raise RuntimeError('unexpected replacement lengths')

    new_hello = bytearray(data[hello_blk * BLOCK:(hello_blk + 1) * BLOCK])
    new_hello[0:len(NEW_HELLO)] = NEW_HELLO
    new_other = bytearray(data[other_blk * BLOCK:(other_blk + 1) * BLOCK])
    new_other[0:len(NEW_OTHER)] = NEW_OTHER

    header_blk = j_first + j_size
    if (header_blk + 1) * BLOCK > len(data):
        raise RuntimeError('journal header outside the volume')
    # Base writer leaves only the header block initialized; check data area empty.
    for i in range(0, 9):
        if any(data[(j_first + i) * BLOCK:(j_first + i + 1) * BLOCK]):
            raise RuntimeError('journal block %d is not empty' % i)

    def jset(logical, buf):
        off = (j_first + logical) * BLOCK
        data[off:off + BLOCK] = buf

    def make_desc(tid, length, mount, realblock):
        b = bytearray(BLOCK)
        leave32(b, 0, tid)
        leave32(b, 4, length)
        leave32(b, 8, mount)
        leave32(b, 12, realblock)
        b[BLOCK - 12:BLOCK - 12 + len(DESC_MAGIC)] = DESC_MAGIC
        return b

    def make_commit(tid, length):
        b = bytearray(BLOCK)
        leave32(b, 0, tid)
        leave32(b, 4, length)
        return b

    # tx1 (committed) -> /hello.bin first block
    jset(0, make_desc(10, 1, 10, hello_blk))
    jset(1, new_hello)
    jset(2, make_commit(10, 1))
    # tx2 (committed) -> /other.bin first block
    jset(3, make_desc(11, 1, 10, other_blk))
    jset(4, new_other)
    jset(5, make_commit(11, 1))
    # tx3 (uncommitted) -> ignored at block 8 (no valid commit)
    jset(6, make_desc(12, 1, 10, hello_blk))
    jset(7, data[hello_blk * BLOCK:(hello_blk + 1) * BLOCK])

    # Journal header: replay starts at offset 0 after transaction 9.
    h = header_blk * BLOCK
    leave32(data, h + 0, 9)       # jh_last_flush_trans_id
    leave32(data, h + 4, 0)       # jh_first_unflushed_offset
    leave32(data, h + 8, 10)      # jh_mount_id
    # Keep/refresh jh_journal from the superblock.
    data[h + 12:h + 44] = data[SB + 12:SB + 44]

    # Not cleanly unmounted.
    leave16(data, SB + 50, 2)
    mark = 'reiserfs base: blocks=%d hello=%d other=%d journal=%d+%d header=%d' % (
        total_blocks, hello_blk, other_blk, j_first, j_size, header_blk)

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('wrote', OUT, 'bytes', os.path.getsize(OUT))
    print(mark, 'tmax', j_tmax, 'jmagic', hex(j_magic))


if __name__ == '__main__':
    main()
