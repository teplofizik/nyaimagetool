#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/ocfs2/ocfs2-journal-dirty.img.gz from the
clean NyaFsTests/Fixtures/ocfs2/ocfs2-journal-base.img.gz 12 MiB OCFS2
writer image (4 KiB blocks/clusters).

The base contains /hello.txt = "hello ocfs2 base" (16 bytes, data block
1307) and /other.txt = "second ocfs2 file" (17 bytes, data block 1308), and
the writer's 4 MiB JBD2 journal file (`journal:0000`, inode 15) starts at
physical block 281 with the standard JBD2 superblock (s_sequence=1,
s_start=1).  The generator writes a legacy (no-checksum) JBD2 log into
journal blocks 1..5:

  * tx1 (committed, sequence 1): descriptor at block 1 with one LAST_TAG
    targeting block 1307, data block 2 containing the whole 4096-byte
    replacement page ("OCFS2 REPLAYED!"), commit block 3;
  * tx2 (uncommitted, sequence 2): descriptor at block 4 targeting block
    1308, data block 5 ("UNCOMMITTED"), no commit block (must be ignored).

The committed data blocks in the image are left unchanged; only the journal
contents are written and the journal inode's id1.journal1.ij_flags is marked
OCFS2_JOURNAL_DIRTY_FL (1) so o2cb/fsck.ocfs2 performs slot recovery.

Expected replay result: /hello.txt = "OCFS2 REPLAYED!", /other.txt unchanged.

Usage (from repo root):
    python3 tools/make_ocfs2_journal_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'ocfs2', 'ocfs2-journal-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'ocfs2', 'ocfs2-journal-dirty.img.gz')

BLOCK = 4096
JBD2_MAGIC = 0xC03B3998
JBD2_DESCRIPTOR = 1
JBD2_COMMIT = 2
TAG_LAST = 0x8


def wbe16(b, o, v):
    struct.pack_into('>H', b, o, v & 0xFFFF)


def wbe32(b, o, v):
    struct.pack_into('>I', b, o, v & 0xFFFFFFFF)


def rbe32(b, o):
    return struct.unpack_from('>I', b, o)[0]


def make_descriptor(seq, blocknr):
    b = bytearray(BLOCK)
    wbe32(b, 0, JBD2_MAGIC)
    wbe32(b, 4, JBD2_DESCRIPTOR)
    wbe32(b, 8, seq)
    # legacy 8-byte journal_block_tag_t: blocknr(u32), checksum(u16), flags(u16)
    wbe32(b, 12, blocknr)
    wbe16(b, 16, 0)
    wbe16(b, 18, TAG_LAST)
    return b


def make_commit(seq):
    b = bytearray(BLOCK)
    wbe32(b, 0, JBD2_MAGIC)
    wbe32(b, 4, JBD2_COMMIT)
    wbe32(b, 8, seq)
    return b


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    if len(data) % BLOCK:
        raise RuntimeError('base size is not block aligned')

    hello_off = data.find(b'hello ocfs2 base')
    other_off = data.find(b'second ocfs2 file')
    if hello_off < 0 or other_off < 0 or hello_off % BLOCK or other_off % BLOCK:
        raise RuntimeError('file data markers not found at block starts')
    hello_blk = hello_off // BLOCK
    other_blk = other_off // BLOCK
    if (hello_blk + 1) * BLOCK > len(data) or (other_blk + 1) * BLOCK > len(data):
        raise RuntimeError('data blocks out of range')

    j_magic_off = data.find(struct.pack('>I', JBD2_MAGIC))
    if j_magic_off < 0 or j_magic_off % BLOCK:
        raise RuntimeError('JBD2 superblock not found at a block boundary')
    journal_start = j_magic_off // BLOCK
    js = journal_start * BLOCK
    if rbe32(data, js + 0x0C) != BLOCK:
        raise RuntimeError('unexpected JBD2 block size')
    maxlen = rbe32(data, js + 0x10)
    first = rbe32(data, js + 0x14)
    sequence = rbe32(data, js + 0x18)
    start = rbe32(data, js + 0x1C)
    if first != 1 or sequence != 1 or start != 1 or maxlen < 6:
        raise RuntimeError('unexpected base JBD2 superblock')
    for i in range(1, 6):
        if any(data[(journal_start + i) * BLOCK:(journal_start + i + 1) * BLOCK]):
            raise RuntimeError('journal data block %d is not empty' % i)

    # tx1 committed: replace the /hello.txt data page.
    new_hello_page = bytearray(data[hello_blk * BLOCK:(hello_blk + 1) * BLOCK])
    new_hello_page[0:16] = b'OCFS2 REPLAYED!!'
    # tx2 uncommitted: attempt to replace the /other.txt data page.
    new_other_page = bytearray(data[other_blk * BLOCK:(other_blk + 1) * BLOCK])
    new_other_page[0:11] = b'UNCOMMITTED'

    data[(journal_start + 1) * BLOCK:(journal_start + 2) * BLOCK] = make_descriptor(1, hello_blk)
    data[(journal_start + 2) * BLOCK:(journal_start + 3) * BLOCK] = new_hello_page
    data[(journal_start + 3) * BLOCK:(journal_start + 4) * BLOCK] = make_commit(1)
    data[(journal_start + 4) * BLOCK:(journal_start + 5) * BLOCK] = make_descriptor(2, other_blk)
    data[(journal_start + 5) * BLOCK:(journal_start + 6) * BLOCK] = new_other_page

    # Mark the journal system inode dirty (id1.journal1.ij_flags |= 1) so
    # fsck.ocfs2/o2cb slot recovery replays the slot journal.
    journal_inode_blocks = []
    for blk in range(len(data) // BLOCK):
        off = blk * BLOCK
        if data[off:off + 7] == b'INODE01' and (struct.unpack_from('<I', data, off + 0x2C)[0] & 0x100):
            journal_inode_blocks.append(blk)
    if len(journal_inode_blocks) != 1:
        raise RuntimeError('unexpected journal inode blocks: %r' % journal_inode_blocks)
    joff = journal_inode_blocks[0] * BLOCK
    struct.pack_into('<I', data, joff + 0xB8,
                     struct.unpack_from('<I', data, joff + 0xB8)[0] | 1)

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('wrote', OUT, 'bytes', os.path.getsize(OUT))
    print('journal_start block', journal_start, 'hello block', hello_blk,
          'other block', other_blk, 'sequence', sequence, 'start', start)


if __name__ == '__main__':
    main()
