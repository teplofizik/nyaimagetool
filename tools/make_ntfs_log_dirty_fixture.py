#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/ntfs/ntfs-log-dirty.img.gz from the clean
ntfs-log-base.img.gz volume.

The clean base is a 16 MiB NTFS volume produced by NyaFs's NtfsWriter with
/hello.txt (resident "hello ntfs"), /big.bin (non-resident 8192 bytes) and
/dir/sub/note.txt (resident "nested note"). This script writes a spec-shaped
NTFS $LogFile (version 1.1 restart pages, record page with standard log
records) containing:

  * a synced boundary record at oldest_lsn (0x1000);
  * committed transaction 1: UpdateResidentValue on /hello.txt
    ("hello ntfs" -> "WORLD NTFS"), followed by ForgetTransaction;
  * uncommitted transaction 4 (no ForgetTransaction): UpdateResidentValue on
    /dir/sub/note.txt (must stay unchanged);
  * committed transaction 3: UpdateNonResidentValue raw cluster update on
    /big.bin first cluster ("WORLD"), followed by ForgetTransaction;

The superblock/client restart area marks the log dirty (flags=0,
client_in_use_list=0). The format follows ntfs-3g's ntfsrecover/playlog and
Windows NTFS log record layout. Verified with ntfsrecover (replays hello.txt
and big.bin, leaves note.txt unchanged).

Usage (from repo root):
    python3 tools/make_ntfs_log_dirty_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'ntfs', 'ntfs-log-base.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'ntfs', 'ntfs-log-dirty.img.gz')

MAGIC_RSTR = 0x52545352
MAGIC_RCRD = 0x44524352
LOG_PAGE = 4096
LOG_FILE_SIZE = 2 * 1024 * 1024

OLDEST_LSN = 0x1000
COMMITTED_LSN = 0x2700
CURRENT_LSN = 0x3000
PAGE_LAST_LSN = 0x2600

ATTR_FILE_NAME = 0x30
ATTR_DATA = 0x80
ATTR_END = 0xffffffff
FILE_MAGIC = 0x454C4946


def be32(data, off):
    return (data[off] << 24) | (data[off+1] << 16) | (data[off+2] << 8) | data[off+3]


def le16(data, off):
    return struct.unpack_from('<H', data, off)[0]


def le32(data, off):
    return struct.unpack_from('<I', data, off)[0]


def le64(data, off):
    return struct.unpack_from('<Q', data, off)[0]


def put_u16(buf, off, val):
    struct.pack_into('<H', buf, off, val & 0xffff)


def put_u32(buf, off, val):
    struct.pack_into('<I', buf, off, val & 0xffffffff)


def put_i64(buf, off, val):
    struct.pack_into('<q', buf, off, val)


def put_u64(buf, off, val):
    struct.pack_into('<Q', buf, off, val)


class NtfsVolume:
    def __init__(self, data):
        self.data = data
        self.bytes_per_sector = le16(data, 0x0B)
        self.sectors_per_cluster = data[0x0D]
        self.cluster_size = self.bytes_per_sector * self.sectors_per_cluster
        self.mft_lcn = le64(data, 0x30)
        rcs = struct.unpack_from('<b', data, 0x40)[0]
        self.mft_record_size = rcs * self.cluster_size if rcs > 0 else (1 << -rcs)
        rec0 = self.read_record_at(self.mft_lcn * self.cluster_size)
        mft_data = self.find_attr(rec0, ATTR_DATA, '')
        if mft_data is None or not mft_data['nonresident']:
            raise RuntimeError('MFT $DATA attribute not found')
        self.mft_runs = mft_data['runs']
        self.mft_size = mft_data['real_size']
        self.records = []
        for idx in range(self.mft_size // self.mft_record_size):
            rec = self.read_mft_record(idx)
            if rec is None:
                continue
            self.records.append(rec)

    def read_stream(self, runs, size, offset, count):
        out = bytearray()
        pos = offset
        remain = count
        ext = []
        vcn = 0
        for lcn, length in runs:
            if lcn is not None:
                ext.append((vcn, lcn, length))
            vcn += length
        while remain > 0:
            v = pos // self.cluster_size
            o = pos % self.cluster_size
            found = None
            for v0, l0, ln in ext:
                if v0 <= v < v0 + ln:
                    found = l0 + (v - v0)
                    break
            if found is None:
                break
            take = min(remain, self.cluster_size - o)
            if pos + take > size:
                take = size - pos
            if take <= 0:
                break
            out += self.data[found * self.cluster_size + o:
                            found * self.cluster_size + o + take]
            pos += take
            remain -= take
        return bytes(out)

    def write_stream(self, runs, offset, payload):
        pos = offset
        remain = len(payload)
        ext = []
        vcn = 0
        for lcn, length in runs:
            if lcn is not None:
                ext.append((vcn, lcn, length))
            vcn += length
        base = 0
        while remain > 0:
            v = pos // self.cluster_size
            o = pos % self.cluster_size
            found = None
            for v0, l0, ln in ext:
                if v0 <= v < v0 + ln:
                    found = l0 + (v - v0)
                    break
            if found is None:
                raise RuntimeError('non-contiguous log stream')
            take = min(remain, self.cluster_size - o)
            self.data[found * self.cluster_size + o:
                      found * self.cluster_size + o + take] = payload[base:base + take]
            pos += take
            remain -= take
            base += take

    def read_mft_record(self, idx):
        rec = self.read_stream(self.mft_runs, self.mft_size,
                               idx * self.mft_record_size, self.mft_record_size)
        if len(rec) != self.mft_record_size:
            return None
        rec = bytearray(rec)
        if not self.deprotect(rec):
            return None
        if le32(rec, 0) != FILE_MAGIC:
            return None
        return rec

    def read_record_at(self, offset):
        rec = bytearray(self.data[offset:offset + self.mft_record_size])
        self.deprotect(rec)
        return rec

    def deprotect(self, rec):
        if len(rec) < 48:
            return False
        usa_ofs = le16(rec, 4)
        usa_count = le16(rec, 6)
        if usa_count < 1 or usa_ofs + usa_count * 2 > len(rec):
            return False
        usn = le16(rec, usa_ofs)
        for i in range(1, usa_count):
            end = i * self.bytes_per_sector
            if end > len(rec):
                return False
            if le16(rec, end - 2) == usn:
                rec[end - 2:end] = rec[usa_ofs + 2 * i:usa_ofs + 2 * i + 2]
        return True

    def protect(self, rec):
        usa_ofs = le16(rec, 4)
        usa_count = le16(rec, 6)
        usn = le16(rec, usa_ofs)
        for i in range(1, usa_count):
            end = i * self.bytes_per_sector
            val = le16(rec, end - 2)
            rec[usa_ofs + 2 * i:usa_ofs + 2 * i + 2] = struct.pack('<H', val)
            rec[end - 2:end] = struct.pack('<H', usn)

    def attrs(self, rec):
        pos = le16(rec, 0x14)
        end = min(len(rec), le32(rec, 0x18))
        out = []
        while pos + 16 <= end:
            typ = le32(rec, pos)
            if typ == ATTR_END:
                break
            length = le32(rec, pos + 4)
            if length < 16 or pos + length > len(rec):
                break
            nonres = rec[pos + 8] != 0
            nlen = rec[pos + 9]
            noff = le16(rec, pos + 0x0A)
            name = bytes(rec[pos + noff:pos + noff + nlen * 2]).decode('utf-16le')
            attr = {'type': typ, 'pos': pos, 'nonresident': nonres, 'name': name,
                    'raw': bytes(rec[pos:pos + length])}
            if nonres:
                run_off = le16(rec, pos + 0x20)
                attr['runs'] = parse_runs(rec[pos:pos + length], run_off)
                attr['real_size'] = le64(rec, pos + 0x30)
            else:
                vlen = le32(rec, pos + 0x10)
                voff = le16(rec, pos + 0x14)
                attr['value_offset'] = voff
                attr['value'] = bytes(rec[pos + voff:pos + voff + vlen])
            out.append(attr)
            pos += length
        return out

    def find_attr(self, rec, typ, name=''):
        for a in self.attrs(rec):
            if a['type'] == typ and a['name'] == name:
                return a
        return None


def parse_runs(buf, pos):
    runs = []
    lcn = 0
    while pos < len(buf):
        h = buf[pos]
        pos += 1
        if h == 0:
            break
        llen = h & 0xF
        olen = (h >> 4) & 0xF
        length = int.from_bytes(buf[pos:pos + llen], 'little')
        pos += llen
        off = int.from_bytes(buf[pos:pos + olen], 'little', signed=True) if olen else 0
        pos += olen
        if off == 0:
            runs.append((None, length))
        else:
            lcn += off
            runs.append((lcn, length))
    return runs


def make_ms_page(page):
    usa_ofs = le16(page, 4)
    usa_count = le16(page, 6)
    usn = le16(page, usa_ofs)
    for i in range(1, usa_count):
        end = i * 512
        val = le16(page, end - 2)
        put_u16(page, usa_ofs + 2 * i, val)
        put_u16(page, end - 2, usn)


def make_restart(clean=False):
    page = bytearray(LOG_PAGE)
    put_u32(page, 0, MAGIC_RSTR)
    put_u16(page, 4, 30)
    put_u16(page, 6, 1 + LOG_PAGE // 512)
    put_u64(page, 8, 0)
    put_u32(page, 16, LOG_PAGE)
    put_u32(page, 20, LOG_PAGE)
    put_u16(page, 24, 48)
    put_u16(page, 26, 1)
    put_u16(page, 28, 1)
    ra = 48
    put_i64(page, ra + 0, CURRENT_LSN)
    put_u16(page, ra + 8, 1)
    put_u16(page, ra + 10, 0xFFFF)
    put_u16(page, ra + 12, 0)
    put_u16(page, ra + 14, 2 if clean else 0)
    seq_bits = 67 - LOG_FILE_SIZE.bit_length()
    put_u32(page, ra + 16, seq_bits)
    ca_ofs = 48
    put_u16(page, ra + 20, ca_ofs + 160)
    put_u16(page, ra + 22, ca_ofs)
    put_i64(page, ra + 24, LOG_FILE_SIZE)
    put_u32(page, ra + 32, 0)
    put_u16(page, ra + 36, 0x30)
    put_u16(page, ra + 38, 0x40)
    put_u32(page, ra + 40, 1)
    put_u32(page, ra + 44, 0)
    cr = ra + ca_ofs
    put_i64(page, cr + 0, OLDEST_LSN)
    put_i64(page, cr + 8, COMMITTED_LSN)
    put_u16(page, cr + 16, 0xFFFF)
    put_u16(page, cr + 18, 0xFFFF)
    put_u16(page, cr + 20, 0)
    put_u32(page, cr + 28, 8)
    page[cr + 32:cr + 32 + 8] = 'NTFS'.encode('utf-16le')
    put_u16(page, 30, 1)  # USN
    make_ms_page(page)
    return page


def make_rcrd(copy_val, last_end_lsn, next_record_offset, usn=2):
    page = bytearray(LOG_PAGE)
    put_u32(page, 0, MAGIC_RCRD)
    put_u16(page, 4, 0x28)
    put_u16(page, 6, 1 + LOG_PAGE // 512)
    put_i64(page, 8, copy_val)
    put_u32(page, 16, 1)  # flags: has record start / not middle
    put_u16(page, 20, 1)  # page_count
    put_u16(page, 22, 0)  # page_position
    put_u16(page, 24, next_record_offset)
    put_i64(page, 32, last_end_lsn)
    put_u16(page, 0x28, usn)
    return page


def make_record(redo_op, undo_op, this_lsn, transaction_id, length, data,
                lcns=None, target_vcn=0, cluster_index=0, record_offset=0,
                attribute_offset=0, target_attribute=0, attribute_flags=0):
    lcns = lcns or []
    lcount = len(lcns)
    redo_field_off = 0x28  # get_redo_offset = 0x30/+0x28 (lcn) or 0x28/+0x28
    data_abs = (0x30 if lcount else 0x28) + redo_field_off
    client_data_len = (redo_field_off + len(data) + 7) & ~7
    total = 0x30 + client_data_len
    rec = bytearray(total)
    put_i64(rec, 0, this_lsn)
    put_u32(rec, 24, client_data_len)
    put_u32(rec, 32, 1)  # LOG_STANDARD
    put_u32(rec, 36, transaction_id)
    put_u16(rec, 0x30, redo_op)
    put_u16(rec, 0x32, undo_op)
    put_u16(rec, 0x34, redo_field_off)
    put_u16(rec, 0x36, length)
    put_u16(rec, 0x38, redo_field_off)
    put_u16(rec, 0x3A, length)
    put_u16(rec, 0x3C, target_attribute)
    put_u16(rec, 0x3E, lcount)
    put_u16(rec, 0x40, record_offset)
    put_u16(rec, 0x42, attribute_offset)
    put_u16(rec, 0x44, cluster_index)
    put_u16(rec, 0x46, attribute_flags)
    put_i64(rec, 0x48, target_vcn)
    off = 0x50
    for lcn in lcns:
        put_i64(rec, off, lcn)
        off += 8
    rec[data_abs:data_abs + len(data)] = data
    return bytes(rec)


def mft_location(vol, record_index):
    vcn = (record_index * vol.mft_record_size) // vol.cluster_size
    cluster_index = ((record_index * vol.mft_record_size) % vol.cluster_size) // 512
    # MFT runs: map vcn to physical lcn
    v = 0
    for lcn, length in vol.mft_runs:
        if lcn is not None and v <= vcn < v + length:
            return vcn, cluster_index, lcn + (vcn - v)
        v += length
    raise RuntimeError('MFT record run not found')


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    vol = NtfsVolume(data)

    # Locate records by their resident data values.
    hello = None
    note = None
    big = None
    for rec in vol.records:
        attr = vol.find_attr(rec, ATTR_DATA, '')
        if attr is None:
            continue
        if not attr['nonresident']:
            if attr['value'] == b'hello ntfs':
                hello = (rec, attr)
            elif attr['value'] == b'nested note':
                note = (rec, attr)
        elif attr['real_size'] == 8192 and attr['runs']:
            big = (rec, attr)
    if hello is None or note is None or big is None:
        raise RuntimeError('expected base files were not found')

    hello_idx = vol.records.index(hello[0])
    note_idx = vol.records.index(note[0])
    big_idx = vol.records.index(big[0])

    hello_vcn, hello_cidx, hello_lcn = mft_location(vol, hello_idx)
    note_vcn, note_cidx, note_lcn = mft_location(vol, note_idx)
    big_lcn = next(lcn for lcn, _ in big[1]['runs'] if lcn is not None)
    hello_pos = hello[1]['pos']
    hello_voff = hello[1]['value_offset']
    note_pos = note[1]['pos']
    note_voff = note[1]['value_offset']

    log = bytearray([0xFF] * LOG_FILE_SIZE)
    log[0:LOG_PAGE] = make_restart(clean=False)
    log[LOG_PAGE:2*LOG_PAGE] = make_restart(clean=False)
    # Temporary/pointer pages 2 and 3 point to the real record page at block 4.
    for blk in (2, 3):
        p = make_rcrd(copy_val=4 * LOG_PAGE, last_end_lsn=OLDEST_LSN,
                      next_record_offset=0x40)
        put_u16(p, 0x28, 2)
        make_ms_page(p)
        log[blk*LOG_PAGE:(blk+1)*LOG_PAGE] = p
    # Empty RCRD page at the last block (ntfsrecover previous-page sentinel).
    last_blk = LOG_FILE_SIZE // LOG_PAGE - 1
    p = make_rcrd(copy_val=0, last_end_lsn=0, next_record_offset=LOG_PAGE)
    put_u16(p, 0x28, 3)
    make_ms_page(p)
    log[last_blk*LOG_PAGE:(last_blk+1)*LOG_PAGE] = p

    records = [
        # synced boundary sentinel, never replayed
        make_record(0, 0, OLDEST_LSN, 2, 0, b''),
        # committed action 1: update resident hello.txt
        make_record(7, 7, 0x2000, 1, len(b'WORLD NTFS'), b'WORLD NTFS',
                    lcns=[hello_lcn], target_vcn=hello_vcn,
                    cluster_index=hello_cidx, record_offset=hello_pos,
                    attribute_offset=hello_voff, target_attribute=0x80,
                    attribute_flags=2),
        make_record(27, 0, 0x2100, 1, 0, b''),
        # transaction 4 has no ForgetTransaction: must not be replayed
        make_record(7, 7, 0x2300, 4, len(b'HACKED NOTE'), b'HACKED NOTE',
                    lcns=[note_lcn], target_vcn=note_vcn,
                    cluster_index=note_cidx, record_offset=note_pos,
                    attribute_offset=note_voff, target_attribute=0x80,
                    attribute_flags=2),
        # committed action 2: raw cluster update of big.bin first cluster
        make_record(8, 8, 0x2500, 3, 5, b'WORLD',
                    lcns=[big_lcn], target_vcn=0, cluster_index=0,
                    record_offset=0, attribute_offset=0,
                    target_attribute=0x80, attribute_flags=0),
        make_record(27, 0, 0x2600, 3, 0, b''),
    ]
    page = make_rcrd(copy_val=PAGE_LAST_LSN, last_end_lsn=PAGE_LAST_LSN,
                     next_record_offset=0x40 + sum(len(r) for r in records))
    off = 0x40
    for rec in records:
        page[off:off + len(rec)] = rec
        off += len(rec)
    make_ms_page(page)
    log[4*LOG_PAGE:5*LOG_PAGE] = page

    # MFT record 2 is $LogFile; use its unnamed non-resident $DATA runs.
    log_rec = vol.records[2]
    log_attr = vol.find_attr(log_rec, ATTR_DATA, '')
    if log_attr is None or not log_attr['nonresident']:
        raise RuntimeError('$LogFile data attribute not found')
    vol.write_stream(log_attr['runs'], 0, log)

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('hello rec', hello_idx, 'vcn/cidx/lcn', hello_vcn, hello_cidx, hello_lcn,
          'note rec', note_idx, 'big rec', big_idx, 'big lcn', big_lcn,
          'log runs', log_attr['runs'], 'written', OUT, os.path.getsize(OUT))


if __name__ == '__main__':
    main()
