#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/jfs/jfs-journal-dirty.img.gz from the clean
NyaFsTests/Fixtures/jfs/jfs-journal-base.img.gz writer image.

The 16 MiB base is a 4096-byte-block JFS volume with /hello.txt (14 bytes,
"hello jfs base", data block 34, inode page block 30 slot 5) and /other.txt
(15 bytes, "second jfs file", data block 35).  The clean base was produced
by the NyaFs JFS writer via NyaImageTool and checked with jfs_fsck -n.

The generator initializes the inline log pages like JFS logFormat() and
appends transactions using the on-disk log record layout (lrd + after-image
segments with lvd descriptors ending each segment).  It leaves the target
metadata/data blocks unchanged and marks both aggregate superblocks dirty.

Chronological log contents:
  * format SYNCPT and a fresh-mount SYNCPT (sync=0);
  * committed tx1: REDOPAGE LOG_DATA on /other.txt -> "OLD REDO..." (must be
    cancelled by the newer NOREDOPAGE filter);
  * committed tx2: NOREDOPAGE LOG_DATA on /other.txt;
  * committed tx3: REDOPAGE LOG_DATA on /hello.txt with a full 4096-byte
    page after-image ("JFS REPLAYED!!"), spanning two log pages;
  * committed tx4: REDOPAGE LOG_DATA on /other.txt -> "OTHER REPLAYED!";
  * committed tx5: REDOPAGE LOG_INODE on /hello.txt inode base (128-byte
    segment) changing uid=1234 gid=5678 mode=0640;
  * uncommitted tx6: REDOPAGE LOG_DATA on /hello.txt ("UNCOMMITTED")
    without a COMMIT record (must be ignored).

Expected replay result: /hello.txt = "JFS REPLAYED!!" with uid 1234/gid
5678/mode 0640, /other.txt = "OTHER REPLAYED!".

Usage (from repo root):
    python3 tools/make_jfs_journal_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'jfs', 'jfs-journal-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'jfs', 'jfs-journal-dirty.img.gz')

SUPER = 0x8000
BLOCK = 4096
PAGE = 4096
LOG_HEADER = 8
LOG_TRAILER = 8
LOG_DATA = PAGE - LOG_HEADER - LOG_TRAILER

HELLO_TEXT = b'hello jfs base'
OTHER_TEXT = b'second jfs file'
NEW_HELLO = b'JFS REPLAYED!!'
NEW_OTHER = b'OTHER REPLAYED!'


def le16(b, o):
    return struct.unpack_from('<H', b, o)[0]


def le32(b, o):
    return struct.unpack_from('<I', b, o)[0]


def i64(b, o):
    return struct.unpack_from('<q', b, o)[0]


def put16(b, o, v):
    struct.pack_into('<H', b, o, v & 0xFFFF)


def put32(b, o, v):
    struct.pack_into('<I', b, o, v & 0xFFFFFFFF)


def put_pxd(b, o, length, addr):
    put32(b, o, (length & 0xFFFFFF) | ((addr >> 32) << 24))
    put32(b, o + 4, addr & 0xFFFFFFFF)


def make_lrd(tid, backchain, typ, data_len, union):
    assert len(union) == 20
    b = bytearray(36)
    put32(b, 0, tid)
    put32(b, 4, backchain)
    put16(b, 8, typ)
    put16(b, 10, data_len)
    put32(b, 12, 0)
    b[16:36] = union
    return bytes(b)


def syncpt_union(sync=0):
    u = bytearray(20)
    put32(u, 0, sync)
    return bytes(u)


def redopage_union(fileset, inode, rtype, l2line, length, addr):
    u = bytearray(20)
    put32(u, 0, fileset)
    put32(u, 4, inode)
    put16(u, 8, rtype)
    put16(u, 10, l2line)
    put_pxd(u, 12, length, addr)
    return bytes(u)


def noredopage_union(fileset, inode, rtype, length, addr):
    u = bytearray(20)
    put32(u, 0, fileset)
    put32(u, 4, inode)
    put16(u, 8, rtype)
    put16(u, 10, 0)
    put_pxd(u, 12, length, addr)
    return bytes(u)


def segments_blob(segments, l2line):
    """segments: list of (offset_lines, data_bytes); each data length must
    be a multiple of the line size.  Layout is data followed by lvd, repeated."""
    out = bytearray()
    line = 1 << l2line
    for off_lines, data in segments:
        assert len(data) % line == 0
        out += data
        out += struct.pack('<HH', off_lines, len(data) // line)
    return bytes(out)


class LogWriter:
    def __init__(self, data, logoff, pages):
        self.data = data
        self.logoff = logoff
        self.pages = pages
        # logFormat(): page 2 has the highest lspn, pages 3.. get 0..
        for pi in range(2, pages):
            off = logoff + pi * PAGE
            lspn = pages - 3 if pi == 2 else pi - 3
            put32(data, off, lspn)
            put16(data, off + 4, 0)
            put16(data, off + 6, LOG_HEADER)
            put32(data, off + PAGE - 8, lspn)
            put16(data, off + PAGE - 6, 0)
            put16(data, off + PAGE - 2, LOG_HEADER)
            data[off + LOG_HEADER:off + PAGE - LOG_TRAILER] = b'\0' * LOG_DATA
        self.page = 2
        self.lspn = pages - 3
        self.eor = LOG_HEADER
        self._update_page()
        # The format SYNCPT record at page 2 offset 8.
        self.append_record(b'', make_lrd(0, 0, 0x4000, 0, syncpt_union(0)))

    def _update_page(self):
        off = self.logoff + self.page * PAGE
        put32(self.data, off, self.lspn)
        put16(self.data, off + 6, self.eor)
        put32(self.data, off + PAGE - 8, self.lspn)
        put16(self.data, off + PAGE - 2, self.eor)

    def next_page(self):
        self.page = 2 if self.page == self.pages - 1 else self.page + 1
        self.lspn += 1
        self.eor = LOG_HEADER
        off = self.logoff + self.page * PAGE
        self.data[off + LOG_HEADER:off + PAGE - LOG_TRAILER] = b'\0' * LOG_DATA

    def append_bytes(self, blob):
        pos = 0
        while pos < len(blob):
            if self.eor >= PAGE - LOG_TRAILER:
                self.next_page()
            off = self.logoff + self.page * PAGE
            n = min(PAGE - LOG_TRAILER - self.eor, len(blob) - pos)
            self.data[off + self.eor:off + self.eor + n] = blob[pos:pos + n]
            self.eor += n
            pos += n
            self._update_page()

    def append_record(self, payload, lrd):
        self.append_bytes(payload + lrd)
        return self.page * PAGE + self.eor

    def append_commit(self, tid):
        return self.append_record(b'', make_lrd(tid, 0, 0x8000, 0, bytes(20)))


def find_inode(data, size, fileset=16):
    candidates = []
    for off in range(0, len(data) - 512, 512):
        if le32(data, off + 4) != fileset:
            continue
        if i64(data, off + 24) != size:
            continue
        nlink = le32(data, off + 40)
        mode = le32(data, off + 52)
        if nlink == 0 or (mode & 0xF000) != 0x8000:
            continue
        candidates.append((off, le32(data, off + 8)))
    if len(candidates) != 1:
        raise RuntimeError('unexpected inode candidates for size %d: %r' % (size, candidates))
    return candidates[0]


def main():
    with gzip.open(BASE, 'rb') as gz:
        data = bytearray(gz.read())

    if data[SUPER:SUPER + 4] != b'JFS1':
        raise RuntimeError('bad JFS magic in base')
    if le32(data, SUPER + 0x10) != BLOCK:
        raise RuntimeError('expected 4096-byte blocks')
    flag = le32(data, SUPER + 0x24)
    if (flag & 0x800) == 0:
        raise RuntimeError('base does not use an inline log')
    if le32(data, SUPER + 0x28) != 0:
        raise RuntimeError('base aggregate is not clean')

    hello_off = data.find(HELLO_TEXT)
    other_off = data.find(OTHER_TEXT)
    if hello_off < 0 or other_off < 0 or hello_off % BLOCK or other_off % BLOCK:
        raise RuntimeError('base file markers not found at block starts')
    hello_blk = hello_off // BLOCK
    other_blk = other_off // BLOCK
    inode_off, hello_ino = find_inode(data, len(HELLO_TEXT))
    if inode_off // BLOCK == hello_blk:
        raise RuntimeError('unexpected inode location')
    inode_blk = inode_off // BLOCK
    inode_page_off = inode_off - inode_blk * BLOCK
    if inode_page_off % 512:
        raise RuntimeError('unaligned inode')
    inode_slot = inode_page_off // 512

    log_pxd = le32(data, SUPER + 0x48)
    log_blocks = log_pxd & 0xFFFFFF
    log_addr = ((log_pxd >> 24) << 32) | le32(data, SUPER + 0x4C)
    logoff = log_addr * BLOCK
    pages = (log_blocks * BLOCK) // PAGE
    logsuper = logoff + PAGE
    if le32(data, logsuper) != 0x87654321:
        raise RuntimeError('base has no valid log superblock')
    if le32(data, logsuper + 12) != pages:
        raise RuntimeError('unexpected log size')

    writer = LogWriter(data, logoff, pages)
    # Fresh mount SYNCPT (logredo stops at the newest SYNCPT with sync=0).
    writer.append_record(b'', make_lrd(0, 0, 0x4000, 0, syncpt_union(0)))

    # tx1 (committed, later cancelled by tx2): full 16-byte line update of other.
    old_other = bytearray(data[other_blk * BLOCK:(other_blk + 1) * BLOCK])
    old_other[0:16] = b'OLD REDO CANCELL'
    data1 = segments_blob([(0, bytes(old_other[:16]))], 4)
    u = redopage_union(16, 4, 0x0080, 4, 1, other_blk)
    writer.append_record(data1, make_lrd(1, 0, 0x0800, len(data1), u))
    writer.append_commit(1)

    # tx2 (committed): NoRedoPage filter for the old /other.txt record.
    u = noredopage_union(16, 4, 0x0080, 1, other_blk)
    writer.append_record(b'', make_lrd(2, 0, 0x0080, 0, u))
    writer.append_commit(2)

    # tx3 (committed): full 4096-byte page after-image of /hello.txt data.
    new_hello_page = bytearray(data[hello_blk * BLOCK:(hello_blk + 1) * BLOCK])
    assert len(NEW_HELLO) == len(HELLO_TEXT)
    new_hello_page[0:len(NEW_HELLO)] = NEW_HELLO
    data3 = segments_blob([(0, bytes(new_hello_page))], 4)
    u = redopage_union(16, 5, 0x0080, 4, 1, hello_blk)
    writer.append_record(data3, make_lrd(3, 0, 0x0800, len(data3), u))
    writer.append_commit(3)

    # tx4 (committed, newer than tx2): small update of /other.txt data.
    new_other_line = NEW_OTHER + b'\0' * (16 - len(NEW_OTHER))
    data4 = segments_blob([(0, new_other_line)], 4)
    u = redopage_union(16, 4, 0x0080, 4, 1, other_blk)
    writer.append_record(data4, make_lrd(4, 0, 0x0800, len(data4), u))
    writer.append_commit(4)

    # tx5 (committed): LOG_INODE base segment (128 bytes) of /hello.txt inode.
    inode_base = bytearray(data[inode_off:inode_off + 128])
    put32(inode_base, 44, 1234)          # di_uid
    put32(inode_base, 48, 5678)          # di_gid
    mode = le32(inode_base, 52)
    put32(inode_base, 52, (mode & ~0xFFF) | 0o640)
    data5 = segments_blob([(inode_slot * 4, bytes(inode_base))], 7)
    u = redopage_union(16, hello_ino, 0x0001, 7, 1, inode_blk)
    writer.append_record(data5, make_lrd(5, 0, 0x0800, len(data5), u))
    writer.append_commit(5)

    # tx6 (uncommitted): newer hello update without COMMIT must be ignored.
    uncommitted = b'UNCOMMITTED!!!\0\0'
    assert len(uncommitted) == 16
    data6 = segments_blob([(0, uncommitted)], 4)
    u = redopage_union(16, 5, 0x0080, 4, 1, hello_blk)
    writer.append_record(data6, make_lrd(6, 0, 0x0800, len(data6), u))

    logend = writer.page * PAGE + writer.eor
    # Mark journal dirty (LOGMOUNT=0, serial=1) and after it the aggregate dirty.
    put32(data, logsuper + 8, 1)          # logsup.serial
    put32(data, logsuper + 28, 0)         # state = LOGMOUNT (dirty)
    put32(data, logsuper + 32, logend)    # end
    for sb in (SUPER, 0xF000):
        put32(data, sb + 0x28, 2)         # s_state = FM_DIRTY
        put32(data, sb + 0x44, 1)         # s_logserial = 1

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('wrote', OUT, 'bytes', os.path.getsize(OUT))
    print('hello block', hello_blk, 'other block', other_blk,
          'inode block', inode_blk, 'slot', inode_slot, 'inode', hello_ino)
    print('log pages', pages, 'logend 0x%x' % logend)


if __name__ == '__main__':
    main()
