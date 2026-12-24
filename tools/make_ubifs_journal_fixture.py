#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/ubifs/ubifs-journal-dirty.img.gz from the clean
NyaFsTests/Fixtures/ubifs/ubifs-journal-base.img.gz raw UBIFS writer image.

The base is a 19-LEB (126976-byte LEB) raw UBIFS image with /hello.txt,
/other.txt and /cut.txt (6000 bytes each, uncompressed data nodes in LEB 10,
index tree in LEB 18, clean master nodes in LEB 1/2, log CS node in LEB 3).

The generator marks the newest master dirty (UBIFS_MST_DIRTY), increments the
commit number and rewrites LEB 3 with a CS node plus two bud references (base
head 1 and data head 2). Two empty main LEBs become buds:

  base bud (head 1):
    - /hello.txt inode update (uid 1234, gid 5678, mode 0640, new mtime)
    - /new.txt dent add (inode max+1)
    - /new.txt inode add (size 5000, two data blocks)
    - /cut.txt truncation node (6000 -> 4096) and inode update (size 4096)
    - /other.txt dent deletion (target inum 0) and inode deletion (nlink 0)
  data bud (head 2):
    - /hello.txt data block 0 replacement ("UBIFS REPLAYED!", 4096 bytes)
    - /new.txt data block 0 and block 1

Expected replay: /hello.txt has new metadata and new block 0 (block 1 stays
committed), /new.txt appears with its 5000-byte content, /cut.txt is 4096 bytes
and its second data block is removed by the truncation node, /other.txt is
deleted from the directory and its inode/data are removed.

Usage (from repo root):
    python3 tools/make_ubifs_journal_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'ubifs', 'ubifs-journal-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'ubifs', 'ubifs-journal-dirty.img.gz')

MAGIC = 0x06101831
TYPE_INO = 0
TYPE_DATA = 1
TYPE_DENT = 2
TYPE_XENT = 3
TYPE_TRUN = 4
TYPE_PAD = 5
TYPE_SB = 6
TYPE_MST = 7
TYPE_REF = 8
TYPE_IDX = 9
TYPE_CS = 10
MST_DIRTY = 0x1
FILE_SIZE = 6000
NEW_SIZE = 5000
CUT_NEW_SIZE = 4096
MAX_INUM = (1 << 64) - 1

TAB = []
for i in range(256):
    c = i
    for _ in range(8):
        c = (c >> 1) ^ 0xEDB88320 if (c & 1) else (c >> 1)
    TAB.append(c)


def crc_raw(data):
    c = 0xFFFFFFFF
    for b in data:
        c = TAB[(c ^ b) & 0xFF] ^ (c >> 8)
    return c & 0xFFFFFFFF


def align8(v):
    return (v + 7) & ~7


def r5_hash(name):
    a = 0
    for ch in name:
        s = ord(ch)
        if s >= 128:
            s -= 256
        a = (a + ((s << 4) & 0xFFFFFFFF)) & 0xFFFFFFFF
        a = (a + ((s >> 4) & 0xFFFFFFFF)) & 0xFFFFFFFF
        a = (a * 11) & 0xFFFFFFFF
    a &= 0x1FFFFFFF
    if a <= 2:
        a += 3
    return a


def write_common(buf, node_type, sqnum, length):
    struct.pack_into('<I', buf, 0, MAGIC)
    struct.pack_into('<I', buf, 4, 0)
    struct.pack_into('<Q', buf, 8, sqnum)
    struct.pack_into('<I', buf, 16, length)
    buf[20] = node_type
    buf[21] = 0
    struct.pack_into('<I', buf, 4, crc_raw(bytes(buf[8:length])))


def make_pad(pad_len, sqnum):
    b = bytearray(28)
    struct.pack_into('<I', b, 0x18, pad_len)
    write_common(b, TYPE_PAD, sqnum, 28)
    return b


def make_cs(sqnum, cmt_no):
    b = bytearray(32)
    struct.pack_into('<Q', b, 0x18, cmt_no)
    write_common(b, TYPE_CS, sqnum, 32)
    return b


def make_ref(lnum, offs, jhead, sqnum):
    b = bytearray(0x40)
    struct.pack_into('<III', b, 0x18, lnum, offs, jhead)
    write_common(b, TYPE_REF, sqnum, 0x40)
    return b


def make_ino_from(base, sqnum, size, uid, gid, mode, nlink, mtime):
    b = bytearray(base[:0xA0])
    if len(b) < 0xA0:
        b = bytearray(0xA0)
    # clear reserved/padding that might differ? copy keeps stable fields.
    struct.pack_into('<Q', b, 0x30, size)
    struct.pack_into('<Q', b, 0x48, mtime)
    struct.pack_into('<I', b, 0x5C, nlink)
    struct.pack_into('<I', b, 0x60, uid)
    struct.pack_into('<I', b, 0x64, gid)
    struct.pack_into('<I', b, 0x68, mode)
    struct.pack_into('<I', b, 0x70, 0)  # data_len (inline data not used)
    write_common(b, TYPE_INO, sqnum, 0xA0)
    return b


def make_new_ino(inum, sqnum, size, uid, gid, mode, nlink, mtime):
    b = bytearray(0xA0)
    struct.pack_into('<II', b, 0x18, inum, 0)
    struct.pack_into('<Q', b, 0x30, size)
    struct.pack_into('<Q', b, 0x38, mtime)
    struct.pack_into('<Q', b, 0x40, mtime)
    struct.pack_into('<Q', b, 0x48, mtime)
    struct.pack_into('<I', b, 0x5C, nlink)
    struct.pack_into('<I', b, 0x60, uid)
    struct.pack_into('<I', b, 0x64, gid)
    struct.pack_into('<I', b, 0x68, mode)
    write_common(b, TYPE_INO, sqnum, 0xA0)
    return b


def make_dent(parent, target, ftype, name, sqnum, key_w1=None):
    nb = name.encode('utf-8')
    if key_w1 is None:
        key_w1 = (TYPE_DENT << 29) | r5_hash(name)
    length = 0x38 + len(nb) + 1
    b = bytearray(length)
    struct.pack_into('<II', b, 0x18, parent, key_w1)
    struct.pack_into('<Q', b, 0x28, target)
    b[0x30] = 0
    b[0x31] = ftype
    struct.pack_into('<H', b, 0x32, len(nb))
    struct.pack_into('<I', b, 0x34, 0)
    b[0x38:0x38 + len(nb)] = nb
    b[0x38 + len(nb)] = 0
    write_common(b, TYPE_DENT, sqnum, length)
    return b


def make_data(inum, block, content, sqnum):
    length = 0x30 + len(content)
    b = bytearray(length)
    struct.pack_into('<II', b, 0x18, inum, (TYPE_DATA << 29) | block)
    struct.pack_into('<I', b, 0x28, len(content))
    struct.pack_into('<H', b, 0x2C, 0)
    struct.pack_into('<H', b, 0x2E, len(content))
    b[0x30:0x30 + len(content)] = content
    write_common(b, TYPE_DATA, sqnum, length)
    return b


def make_trun(inum, old_size, new_size, sqnum):
    b = bytearray(0x38)
    struct.pack_into('<I', b, 0x18, inum)
    struct.pack_into('<Q', b, 0x28, old_size)
    struct.pack_into('<Q', b, 0x30, new_size)
    write_common(b, TYPE_TRUN, sqnum, 0x38)
    return b


def looks_like_node(d, off):
    if off + 24 > len(d) or struct.unpack_from('<I', d, off)[0] != MAGIC:
        return None
    nl = struct.unpack_from('<I', d, off + 16)[0]
    if nl < 24 or off + nl > len(d):
        return None
    stored = struct.unpack_from('<I', d, off + 4)[0]
    if stored != crc_raw(d[off + 8:off + nl]):
        return None
    return nl, d[off + 20], struct.unpack_from('<Q', d, off + 8)[0]


def iter_nodes(d, leb_size):
    for lnum in range(len(d) // leb_size):
        base = lnum * leb_size
        off = 0
        while off + 8 <= leb_size:
            info = looks_like_node(d, base + off)
            if info is None:
                if d[base + off:base + off + 4] == b'\xff\xff\xff\xff':
                    break
                if d[base + off] == 0xCE:
                    off += 8
                    continue
                break
            nl, nt, sq = info
            if nt == TYPE_PAD:
                pad_len = struct.unpack_from('<I', d, base + off + 0x18)[0]
                off += nl + pad_len
                continue
            yield lnum, off, nt, nl, sq, base + off
            off += align8(nl)


def build_leb(leb_size, nodes_and_sq, pad_sq):
    """Fit nodes at 8-byte aligned offsets and append a PAD node to the end."""
    leb = bytearray(b'\xff' * leb_size)
    off = 0
    for node in nodes_and_sq:
        al = align8(len(node))
        if off + al > leb_size - 28:
            raise RuntimeError('bud LEB overflow')
        leb[off:off + len(node)] = node
        off += al
    pad_len = leb_size - off - 28
    if pad_len < 0 or ((pad_len + 28) & 7):
        raise RuntimeError('bad pad length')
    pad = make_pad(pad_len, pad_sq)
    leb[off:off + len(pad)] = pad
    return leb


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    if struct.unpack_from('<I', data, 0)[0] != MAGIC or data[0x14] != TYPE_SB:
        raise RuntimeError('bad UBIFS superblock')
    min_io = struct.unpack_from('<I', data, 0x20)[0]
    leb_size = struct.unpack_from('<I', data, 0x24)[0]
    leb_cnt = struct.unpack_from('<I', data, 0x28)[0]
    log_lebs = struct.unpack_from('<I', data, 0x38)[0]
    lpt_lebs = struct.unpack_from('<I', data, 0x3C)[0]
    orph_lebs = struct.unpack_from('<I', data, 0x40)[0]
    if len(data) != leb_cnt * leb_size:
        raise RuntimeError('base geometry mismatch')
    main_first = 1 + 2 + log_lebs + lpt_lebs + orph_lebs

    dents = {}
    inode_nodes = {}
    dent_nodes = {}
    data_nodes = {}
    max_sq = 0
    for lnum, off, nt, nl, sq, abs_off in iter_nodes(data, leb_size):
        max_sq = max(max_sq, sq)
        if nt == TYPE_DENT:
            parent, w1 = struct.unpack_from('<II', data, abs_off + 0x18)
            target = struct.unpack_from('<Q', data, abs_off + 0x28)[0]
            nlen = struct.unpack_from('<H', data, abs_off + 0x32)[0]
            name = data[abs_off + 0x38:abs_off + 0x38 + nlen].decode('utf-8')
            if parent == 1:
                dents[name] = (target, w1, bytes(data[abs_off:abs_off + nl]))
                dent_nodes[name] = (lnum, off, abs_off, w1, target)
        elif nt == TYPE_INO:
            inum = struct.unpack_from('<I', data, abs_off + 0x18)[0]
            inode_nodes[inum] = bytes(data[abs_off:abs_off + nl])
        elif nt == TYPE_DATA:
            inum, w1 = struct.unpack_from('<II', data, abs_off + 0x18)
            data_nodes[(inum, w1 & 0x1FFFFFFF)] = (lnum, off, abs_off)

    for name in ('hello.txt', 'other.txt', 'cut.txt'):
        if name not in dents:
            raise RuntimeError('missing base dent /' + name)
    hello_ino = dents['hello.txt'][0]
    other_ino = dents['other.txt'][0]
    cut_ino = dents['cut.txt'][0]
    for inum in (hello_ino, other_ino, cut_ino):
        if inum not in inode_nodes:
            raise RuntimeError('missing base inode %d' % inum)
    new_ino = max(inode_nodes) + 1

    # Find the master nodes and parse the base commit number/flags.
    master_locs = []
    for leb in (1, 2):
        base = leb * leb_size
        for off in range(0, leb_size - 0x200 + 1, 8):
            info = looks_like_node(data, base + off)
            if info and info[1] == TYPE_MST:
                master_locs.append((leb, off))
                break
    if len(master_locs) != 2:
        raise RuntimeError('expected two master nodes, got %r' % (master_locs,))
    base_mst_abs = master_locs[0][0] * leb_size + master_locs[0][1]
    base_mst = bytes(data[base_mst_abs:base_mst_abs + 0x200])
    base_cmt = struct.unpack_from('<Q', base_mst, 0x20)[0]
    base_flags = struct.unpack_from('<I', base_mst, 0x28)[0]
    max_sq = max(max_sq, struct.unpack_from('<Q', base_mst, 8)[0])

    # Pick two empty main-area LEBs (excluding the reserved GC LEB).
    gc_lnum = struct.unpack_from('<I', base_mst, 0x3C)[0]
    empty = []
    for lnum in range(main_first, leb_cnt):
        if lnum == gc_lnum:
            continue
        if all(b == 0xFF for b in data[lnum * leb_size:(lnum + 1) * leb_size]):
            empty.append(lnum)
    if len(empty) < 2:
        raise RuntimeError('need two empty main LEBs, found %r' % empty)
    bud_base = empty[-2]
    bud_data = empty[-1]

    # Sequence numbers.
    cs_sq = max_sq + 10
    ref_base_sq = cs_sq + 1
    ref_data_sq = cs_sq + 2
    sq = cs_sq + 3
    entries = []

    # Base bud entries.
    hello_ino_upd = make_ino_from(inode_nodes[hello_ino], sq, FILE_SIZE, 1234, 5678, 0x81A0, 1, 1700000100)
    entries.append(hello_ino_upd)
    sq += 1

    new_dent = make_dent(1, new_ino, 0, 'new.txt', sq)
    entries.append(new_dent)
    sq += 1

    new_ino_node = make_new_ino(new_ino, sq, NEW_SIZE, 222, 333, 0x81A4, 1, 1700000200)
    entries.append(new_ino_node)
    sq += 1

    trun_node = make_trun(cut_ino, FILE_SIZE, CUT_NEW_SIZE, sq)
    entries.append(trun_node)
    sq += 1

    cut_ino_upd = make_ino_from(inode_nodes[cut_ino], sq, CUT_NEW_SIZE, 0, 0, 0x81A4, 1, 1700000300)
    entries.append(cut_ino_upd)
    sq += 1

    other_w1 = dents['other.txt'][1]
    other_del_dent = make_dent(1, 0, 0, 'other.txt', sq, key_w1=other_w1)
    entries.append(other_del_dent)
    sq += 1

    other_del_ino = make_ino_from(inode_nodes[other_ino], sq, FILE_SIZE, 0, 0, 0x81A4, 0, 1700000400)
    entries.append(other_del_ino)
    sq += 1

    # New data bud entries.
    hello_blk0 = bytearray(((i * 17 + 9) & 0xFF) for i in range(4096))
    hello_blk0[0:16] = b'UBIFS REPLAYED!!'
    assert len(hello_blk0) == 4096
    entries_data = [make_data(hello_ino, 0, hello_blk0, sq)]
    sq += 1

    new_content = bytearray(((i * 23 + 1) & 0xFF) for i in range(NEW_SIZE))
    new_content[0:16] = b'NEW UBIFS FILE!!'
    entries_data.append(make_data(new_ino, 0, new_content[:4096], sq))
    sq += 1
    entries_data.append(make_data(new_ino, 1, new_content[4096:], sq))
    sq += 1

    master_sq = sq + 10

    # Write log LEB 3: CS + refs + pad.
    log_leb = build_leb(leb_size, [
        make_cs(cs_sq, base_cmt + 1),
        make_ref(bud_base, 0, 1, ref_base_sq),
        make_ref(bud_data, 0, 2, ref_data_sq),
    ], cs_sq)
    data[3 * leb_size:4 * leb_size] = log_leb

    # Write bud LEBs.
    data[bud_base * leb_size:(bud_base + 1) * leb_size] = build_leb(leb_size, entries, cs_sq + 3)
    data[bud_data * leb_size:(bud_data + 1) * leb_size] = build_leb(leb_size, entries_data, cs_sq + 3)

    # Update both master copies: dirty, new commit number/highest inum/sqnum.
    mst = bytearray(base_mst)
    struct.pack_into('<Q', mst, 0x18, new_ino)
    struct.pack_into('<Q', mst, 0x20, base_cmt + 1)
    struct.pack_into('<I', mst, 0x28, base_flags | MST_DIRTY)
    write_common(mst, TYPE_MST, master_sq, 0x200)
    for (leb, off) in master_locs:
        abs_off = leb * leb_size + off
        data[abs_off:abs_off + 0x200] = mst

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('wrote', OUT, 'bytes', os.path.getsize(OUT))
    print('inums hello/other/cut/new:', hello_ino, other_ino, cut_ino, new_ino)
    print('bud base/data LEB:', bud_base, bud_data, 'cs_sq', cs_sq, 'master_sq', master_sq,
          'entries', len(entries) + len(entries_data))


if __name__ == '__main__':
    main()
