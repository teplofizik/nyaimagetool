#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/hfsplus/hfsplus-journal-dirty.img.gz from the
clean hfsplus-journal-base.img.gz (32 MiB NyaFs HfsPlus writer volume with
/hello.txt="hello hfsplus" at block 6 and /other.txt="second file" at block 7).

The journal is placed in free allocation blocks 4096 (JIB) and 4097..4224
(512 KiB journal) and marked allocated in the volume bitmap; both primary and
alternate volume headers are marked journaled (kHFSVolumeJournaledBit 0x2000)
and point at the JIB. The journal header uses the native big-endian journal
format (JNLx / 0x12345678) and contains two wrapped transactions:

  * tx1 (seq 7), blhdr at 0x7F000, data wrapped to offset 0x200:
    updates allocation block 6 (hello.txt data) to "HFS+ JOURNAL!";
  * tx2 (seq 8), blhdr at 0x1200, data at 0x2200:
    updates allocation block 7 (other.txt data) to "OTHER FILE!";

Each transaction uses a 4096-byte block_list_header area with one block_info
entry, block checksums (BLHDR_CHECK_CHECKSUMS) and FIRST_HEADER. The layout
follows Apple's core/hfs_journal.c. journal start=0x7F000, end=0x3200
(512 entries ring).

Usage (from repo root):
    python3 tools/make_hfsplus_journal_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'hfsplus', 'hfsplus-journal-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'hfsplus', 'hfsplus-journal-dirty.img.gz')

VH = 1024
JIB_BLOCK = 4096
JOURNAL_START_BLOCK = 4097
JOURNAL_BLOCKS = 128
JOURNAL_SIZE = JOURNAL_BLOCKS * 4096
JHDR_SIZE = 512
BLHDR_SIZE = 4096
TX1_START = 0x7F000
TX2_START = 0x1200
TX2_END = 0x3200


def calc_checksum(data):
    cksum = 0
    for b in data:
        cksum = ((cksum << 8) ^ (cksum + b)) & 0xFFFFFFFF
    return (~cksum) & 0xFFFFFFFF


def put16(buf, off, val):
    struct.pack_into('>H', buf, off, val & 0xFFFF)


def put32(buf, off, val):
    struct.pack_into('>I', buf, off, val & 0xFFFFFFFF)


def put64(buf, off, val):
    struct.pack_into('>Q', buf, off, val & 0xFFFFFFFFFFFFFFFF)


def read_bitmap_bit(data, bitmap_start, block_size, block):
    off = bitmap_start * block_size + block // 8
    return (data[off] & (0x80 >> (block % 8))) != 0


def set_bitmap_bit(data, bitmap_start, block_size, block):
    off = bitmap_start * block_size + block // 8
    data[off] |= 0x80 >> (block % 8)


def make_journal_header(start, end, size, blhdr_size, jhdr_size, seq):
    buf = bytearray(jhdr_size)
    put32(buf, 0, 0x4A4E4C78)      # JNLx
    put32(buf, 4, 0x12345678)      # ENDIAN_MAGIC
    put64(buf, 8, start)
    put64(buf, 16, end)
    put64(buf, 24, size)
    put32(buf, 32, blhdr_size)
    put32(buf, 36, 0)              # checksum placeholder
    put32(buf, 40, jhdr_size)
    put32(buf, 44, seq)
    put32(buf, 36, calc_checksum(buf[:44]))
    return buf


def make_block_list_header(target_block, block_size, seq, data):
    hdr = bytearray(BLHDR_SIZE)
    max_blocks = BLHDR_SIZE // 16 - 1
    bytes_used = BLHDR_SIZE + block_size
    put16(hdr, 0, max_blocks)
    put16(hdr, 2, 2)
    put32(hdr, 4, bytes_used)
    put32(hdr, 8, 0)               # checksum placeholder
    put32(hdr, 12, 0x0003)         # BLHDR_CHECK_CHECKSUMS | BLHDR_FIRST_HEADER
    # binfo[0]: bnum=0, bsize=0, sequence_num at offset 16+8+4=28
    put64(hdr, 16, 0)
    put32(hdr, 24, 0)
    put32(hdr, 28, seq)
    # binfo[1]: target block
    put64(hdr, 32, target_block)
    put32(hdr, 40, block_size)
    put32(hdr, 44, calc_checksum(data))
    put32(hdr, 8, calc_checksum(hdr[:32]))
    return hdr


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    block_size = struct.unpack_from('>I', data, VH + 40)[0]
    total_blocks = struct.unpack_from('>I', data, VH + 44)[0]
    free_blocks = struct.unpack_from('>I', data, VH + 48)[0]
    if block_size != 4096:
        raise RuntimeError('unexpected block size')

    alloc_fork = VH + 112
    alloc_start = struct.unpack_from('>I', data, alloc_fork + 16)[0]
    alloc_blocks = struct.unpack_from('>I', data, alloc_fork + 20)[0]
    if alloc_blocks != 1:
        raise RuntimeError('expected single-block allocation bitmap')
    for blk in range(JIB_BLOCK, JOURNAL_START_BLOCK + JOURNAL_BLOCKS):
        if blk >= total_blocks or read_bitmap_bit(data, alloc_start, block_size, blk):
            raise RuntimeError('journal block is not free: %d' % blk)

    # Mark JIB + journal allocation blocks used.
    for blk in range(JIB_BLOCK, JOURNAL_START_BLOCK + JOURNAL_BLOCKS):
        set_bitmap_bit(data, alloc_start, block_size, blk)
    free_blocks -= 1 + JOURNAL_BLOCKS

    # Both volume headers: journaled attribute, journalInfoBlock, freeBlocks.
    for vh in (VH, len(data) - 1024):
        attrs = struct.unpack_from('>I', data, vh + 4)[0]
        put32(data, vh + 4, attrs | 0x2000)
        put32(data, vh + 12, JIB_BLOCK)
        put32(data, vh + 48, free_blocks)

    jib_off = JIB_BLOCK * block_size
    journal_off = JOURNAL_START_BLOCK * block_size
    jib = bytearray(block_size)
    put32(jib, 0, 0x00000001)      # kJIJournalInFSMask
    put64(jib, 36, journal_off)
    put64(jib, 44, JOURNAL_SIZE)
    data[jib_off:jib_off + block_size] = jib

    block6 = bytearray(data[6 * block_size:7 * block_size])
    block6[0:13] = b'HFS+ JOURNAL!'
    block7 = bytearray(data[7 * block_size:8 * block_size])
    block7[0:11] = b'OTHER FILE!'

    hdr1 = make_block_list_header(6, block_size, 7, bytes(block6))
    hdr2 = make_block_list_header(7, block_size, 8, bytes(block7))

    journal = bytearray(JOURNAL_SIZE)
    journal[0:JHDR_SIZE] = make_journal_header(TX1_START, TX2_END, JOURNAL_SIZE,
                                               BLHDR_SIZE, JHDR_SIZE, 7)
    # tx1: header at end of journal, data wraps to JHDR_SIZE.
    journal[TX1_START:TX1_START + BLHDR_SIZE] = hdr1
    journal[JHDR_SIZE:JHDR_SIZE + block_size] = block6
    # tx2: header 0x1200, data 0x2200.
    journal[TX2_START:TX2_START + BLHDR_SIZE] = hdr2
    journal[TX2_START + BLHDR_SIZE:TX2_START + BLHDR_SIZE + block_size] = block7
    data[journal_off:journal_off + JOURNAL_SIZE] = journal

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('base free', free_blocks + 1 + JOURNAL_BLOCKS, '->', free_blocks,
          'jib block', JIB_BLOCK, 'journal off', hex(journal_off),
          'size', hex(JOURNAL_SIZE), 'written', OUT, os.path.getsize(OUT))


if __name__ == '__main__':
    main()
