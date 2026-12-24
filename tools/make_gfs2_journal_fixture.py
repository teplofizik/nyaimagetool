#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/gfs2/gfs2-journal-dirty.img.gz from the clean
NyaFsTests/Fixtures/gfs2/gfs2-journal-base.img.gz 32 MiB GFS2 writer image.

The base contains /hello.bin (6000 bytes, data blocks 2342/2343, dinode block
2340, starts with "HELLO GFS2 BASE!") and /other.bin (6000 bytes, blocks
2344/2345, dinode block 2341, starts with "OTHER GFS2 FILE!"). The 8 MiB
journal (journal0, dinode block 18, 2048 data blocks via its pointer tree) is
fully populated with valid clean log headers.

The generator writes an active journal region [tail=0, head=9):
  block 0: metadata descriptor (ld_length=2, ld_data1=1) target 2340
  block 1: new hello dinode (uid=1234, gid=5678, mode=0640)
  block 2: metadata descriptor (ld_length=2, ld_data1=1) target 2341
  block 3: modified other dinode (uid=99) -> revoked below
  block 4: revoke descriptor (ld_length=1, ld_data1=1) -> revokes block 2341
  block 5: JDATA descriptor target 2342 escaped=1
  block 6: new hello data block (leading GFS2 magic zeroed in the log)
  block 7: JDATA descriptor target 2344 escaped=0
  block 8: new other data block ("OTHER REPLAYED!!")
  block 9: dirty log header (flags=GFS2_LOG_HEAD_FLUSH_NORMAL, tail=0,
           sequence=10000, blkno=9, valid hash/crc)
  blocks 10..2047: clean UNMOUNT headers with sequences 11..2048.

Expected replay: /hello.bin metadata uid=1234 gid=5678 mode=0640 and data
starting with GFS2 magic + "GFS2REPLAY!!"; /other.bin data starting with
"OTHER REPLAYED!!" while its dinode metadata stays unchanged (uid 0, revoked).
Three blocks are replayed (hello dinode, hello data, other data).

Usage (from repo root):
    python3 tools/make_gfs2_journal_fixture.py
"""
import gzip
import os
import struct
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'gfs2', 'gfs2-journal-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'gfs2', 'gfs2-journal-dirty.img.gz')

BLOCK = 4096
MAGIC = 0x01161970
META_HEADER = 24
DINODE_SIZE = 232
META_LH = 8
META_LD = 9
META_LB = 12
META_DI = 4
FORMAT_LH = 800
FORMAT_LD = 900
FORMAT_LB = 1000
FORMAT_DI = 400
LD_METADATA = 300
LD_REVOKE = 301
LD_JDATA = 302
LOG_HEAD_UNMOUNT = 0x00000001
LOG_HEAD_USERSPACE = 0x80000000
LOG_HEAD_FLUSH_NORMAL = 0x00000002


def be32(b, o):
    return struct.unpack_from('>I', b, o)[0]


def be64(b, o):
    return struct.unpack_from('>Q', b, o)[0]


def wbe32(b, o, v):
    struct.pack_into('>I', b, o, v & 0xFFFFFFFF)


def wbe64(b, o, v):
    struct.pack_into('>Q', b, o, v & 0xFFFFFFFFFFFFFFFF)


def crc32c_raw(data):
    crc = 0xFFFFFFFF
    for byte in data:
        crc ^= byte
        for _ in range(8):
            crc = ((crc >> 1) ^ 0x82F63B78) if (crc & 1) else (crc >> 1)
    return crc & 0xFFFFFFFF


def write_meta_header(buf, typ, fmt):
    wbe32(buf, 0, MAGIC)
    wbe32(buf, 4, typ)
    wbe64(buf, 8, 0)
    wbe32(buf, 16, fmt)
    wbe32(buf, 20, 0)


def make_log_header(seq, flags, tail, blkno, addr, jinode):
    b = bytearray(BLOCK)
    write_meta_header(b, META_LH, FORMAT_LH)
    wbe64(b, 24, seq)
    wbe32(b, 32, flags)
    wbe32(b, 36, tail)
    wbe32(b, 40, blkno)
    wbe64(b, 64, addr)
    wbe64(b, 72, jinode)
    # lh_hash over first 48 bytes with hash field zero
    wbe32(b, 44, zlib.crc32(bytes(b[:48])) & 0xFFFFFFFF)
    # lh_crc over [52, blocksize) (raw crc32c, no final xor); must include
    # lh_addr/lh_jinode, so it is computed last.
    wbe32(b, 48, crc32c_raw(bytes(b[52:])))
    return b


def make_desc(ld_type, ld_length, ld_data1):
    b = bytearray(BLOCK)
    write_meta_header(b, META_LD, FORMAT_LD)
    wbe32(b, 24, ld_type)
    wbe32(b, 28, ld_length)
    wbe32(b, 32, ld_data1)
    wbe32(b, 36, 0)
    return b


def inode_data_blocks(d, blk):
    height = struct.unpack_from('>H', d, blk * BLOCK + 138)[0]
    ptr_count = (BLOCK - DINODE_SIZE) // 8
    ptrs = [be64(d, blk * BLOCK + DINODE_SIZE + i * 8) for i in range(ptr_count)]
    out = []

    def walk(level, plist):
        for p in plist:
            if p == 0:
                continue
            if level == 1:
                out.append(p)
            else:
                if be32(d, p * BLOCK) != MAGIC or be32(d, p * BLOCK + 4) != 5 or be32(d, p * BLOCK + 16) != 500:
                    raise RuntimeError('bad indirect block %d' % p)
                c = (BLOCK - META_HEADER) // 8
                child = [be64(d, p * BLOCK + META_HEADER + i * 8) for i in range(c)]
                walk(level - 1, child)

    if height > 0:
        walk(height, ptrs)
    return out


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    if be32(data, 128 * 512) != MAGIC or be32(data, 128 * 512 + 4) != 1:
        raise RuntimeError('bad GFS2 superblock magic')
    bsize = be32(data, 128 * 512 + 36)
    if bsize != BLOCK:
        raise RuntimeError('unexpected block size')
    total_blocks = len(data) // BLOCK

    hello_off = data.find(b'HELLO GFS2 BASE!')
    other_off = data.find(b'OTHER GFS2 FILE!')
    if hello_off < 0 or other_off < 0 or hello_off % BLOCK or other_off % BLOCK:
        raise RuntimeError('file markers not found at block starts')
    hello_blk = hello_off // BLOCK
    other_blk = other_off // BLOCK
    if other_blk != hello_blk + 2:
        raise RuntimeError('unexpected data block layout')

    # Find the 8 MiB journal inode (formal ino 1, height 2) and its data blocks.
    journal_dinode = None
    for blk in range(total_blocks):
        off = blk * BLOCK
        if be32(data, off) == MAGIC and be32(data, off + 4) == META_DI and be32(data, off + 16) == FORMAT_DI:
            if be64(data, off + 56) == 8 * 1024 * 1024:
                journal_dinode = blk
                break
    if journal_dinode is None:
        raise RuntimeError('journal dinode not found')
    jblocks = inode_data_blocks(data, journal_dinode)
    if len(jblocks) != 2048:
        raise RuntimeError('unexpected journal block count %d' % len(jblocks))

    # Find hello/other dinodes by their first data block.
    def find_dinode(target_blk):
        found = []
        for blk in range(total_blocks):
            off = blk * BLOCK
            if be32(data, off) == MAGIC and be32(data, off + 4) == META_DI and be32(data, off + 16) == FORMAT_DI:
                if be64(data, off + 56) != 6000:
                    continue
                blocks = inode_data_blocks(data, blk)
                if blocks and blocks[0] == target_blk:
                    found.append(blk)
        if len(found) != 1:
            raise RuntimeError('unexpected dinode candidates for block %d: %r' % (target_blk, found))
        return found[0]

    hello_ino = find_dinode(hello_blk)
    other_ino = find_dinode(other_blk)

    new_hello_ino = bytearray(data[hello_ino * BLOCK:(hello_ino + 1) * BLOCK])
    wbe32(new_hello_ino, 40, (be32(new_hello_ino, 40) & ~0xFFF) | 0o640)
    wbe32(new_hello_ino, 44, 1234)
    wbe32(new_hello_ino, 48, 5678)
    new_other_ino = bytearray(data[other_ino * BLOCK:(other_ino + 1) * BLOCK])
    wbe32(new_other_ino, 44, 99)  # must be revoked

    new_hello_data = bytearray(data[hello_blk * BLOCK:(hello_blk + 1) * BLOCK])
    game = bytes([0x01, 0x16, 0x19, 0x70]) + b'GFS2REPLAY!!'
    assert len(game) == 16
    new_hello_data[0:16] = game
    new_other_data = bytearray(data[other_blk * BLOCK:(other_blk + 1) * BLOCK])
    new_other_data[0:16] = b'OTHER REPLAYED!!'

    j = [None] * 2048

    d0 = make_desc(LD_METADATA, 2, 1)
    wbe64(d0, 72, hello_ino)
    j[0] = d0
    j[1] = new_hello_ino

    d2 = make_desc(LD_METADATA, 2, 1)
    wbe64(d2, 72, other_ino)
    j[2] = d2
    j[3] = new_other_ino

    r4 = make_desc(LD_REVOKE, 1, 1)
    wbe64(r4, 72, other_ino)
    j[4] = r4

    d5 = make_desc(LD_JDATA, 2, 1)
    wbe64(d5, 72, hello_blk)
    wbe64(d5, 80, 1)  # escaped
    j[5] = d5
    logged_hello = bytearray(new_hello_data)  # whole block edited, log block magic escaped
    wbe32(logged_hello, 0, 0)
    j[6] = logged_hello

    d7 = make_desc(LD_JDATA, 2, 1)
    wbe64(d7, 72, other_blk)
    wbe64(d7, 80, 0)
    j[7] = d7
    j[8] = new_other_data

    j[9] = make_log_header(10000, LOG_HEAD_FLUSH_NORMAL, 0, 9, jblocks[9], journal_dinode)
    for i in range(10, 2048):
        j[i] = make_log_header(i + 1, LOG_HEAD_UNMOUNT | LOG_HEAD_USERSPACE, 0, i,
                               jblocks[i], journal_dinode)

    for logical, block in enumerate(j):
        phys = jblocks[logical]
        if phys <= 0 or phys >= total_blocks:
            raise RuntimeError('journal block %d maps outside volume: %d' % (logical, phys))
        data[phys * BLOCK:(phys + 1) * BLOCK] = block

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('wrote', OUT, 'bytes', os.path.getsize(OUT))
    print('journal dinode', journal_dinode, 'hello data/ino', hello_blk, hello_ino,
          'other data/ino', other_blk, other_ino, 'first journal phys', jblocks[0],
          'head phys', jblocks[9])


if __name__ == '__main__':
    main()
