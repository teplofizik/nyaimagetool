#!/usr/bin/env python3
"""Independent checker for Apple SOS / ProDOS filesystem images.

Supports DOS 3.3 sector-ordered .dsk/.do images and ProDOS/SOS block-ordered
.po images (auto-detected), recursive subdirectories, seedling/sapling/tree
storage with sparse zero blocks, SOS/ProDOS timestamps, file types/aux types,
the free-block bitmap (1 = free) and SHA-256 of every file.

Usage:
    sos_tool.py check <image[.gz]> [--order auto|dos33|prodos] [--no-bitmap]
"""
import argparse
import gzip
import hashlib
import struct
import sys

BLOCK = 512
SECTOR = 256
SPT = 16
PRODOS_TO_DOS = [0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15]


def read_block(data, block, prodos):
    if block < 0 or (block + 1) * BLOCK > len(data):
        return None
    if prodos:
        return data[block * BLOCK:(block + 1) * BLOCK]
    if len(data) % (SPT * SECTOR):
        return None
    track, slot = divmod(block, 8)
    s0 = slot * 2
    o0 = (track * SPT + PRODOS_TO_DOS[s0]) * SECTOR
    o1 = (track * SPT + PRODOS_TO_DOS[s0 + 1]) * SECTOR
    if o0 + SECTOR > len(data) or o1 + SECTOR > len(data):
        return None
    return data[o0:o0 + SECTOR] + data[o1:o1 + SECTOR]


def printable(blob, offset, length):
    return (length > 0 and offset >= 0 and offset + length <= len(blob) and
            all(0x20 <= b <= 0x7E for b in blob[offset:offset + length]))


def score(data, prodos, require_signature=False):
    block = read_block(data, 2, prodos)
    if block is None:
        return -1
    prev, nxt = struct.unpack_from('<HH', block, 0)
    if prev != 0 or nxt in (1, 2):
        return -1
    h = 4
    if (block[h] >> 4) != 0xF:
        return -1
    nlen = block[h] & 0xF
    if not (1 <= nlen <= 15) or not printable(block, h + 1, nlen):
        return -1
    marker = block[h + 0x10]
    if require_signature and marker != 0x75:
        return -1
    el = block[h + 0x1F]
    epb = block[h + 0x20]
    if el < 39 or epb < 1 or 4 + el * epb > BLOCK:
        return -1
    fcnt = struct.unpack_from('<H', block, h + 0x21)[0]
    bmap = struct.unpack_from('<H', block, h + 0x23)[0]
    total = struct.unpack_from('<H', block, h + 0x25)[0]
    capacity = len(data) // BLOCK
    if total < 8 or total > capacity or bmap < 2 or bmap >= total:
        return -1
    bm_blocks = (total + 4095) // 4096
    if bmap + bm_blocks > total:
        return -1
    result = 250 if marker == 0x75 else 50
    blk = 2
    seen = set()
    for chain in range(16):
        if blk in seen or blk < 2 or blk >= total:
            result -= 20
            break
        seen.add(blk)
        raw = block if blk == 2 else read_block(data, blk, prodos)
        if raw is None:
            result -= 20
            break
        first = (chain == 0)
        start = 4 + (el if first else 0)
        count = epb - (1 if first else 0)
        for i in range(count):
            off = start + i * el
            if off + 39 > BLOCK:
                break
            b0 = raw[off]
            if b0 == 0:
                continue
            st = b0 >> 4
            nl = b0 & 0xF
            if not (1 <= nl <= 15) or not printable(raw, off + 1, nl):
                result -= 10
                continue
            if st in (1, 2, 3, 0xD):
                key = struct.unpack_from('<H', raw, off + 17)[0]
                result += 8 if 2 <= key < total else -4
            else:
                result -= 6
        blk = struct.unpack_from('<H', raw, 2)[0]
        if blk == 0:
            break
    return result if result > 0 else -1


def detect(data, requested, require_signature=False):
    orders = {'dos33': [False], 'prodos': [True],
              'auto': [False, True]}[requested]
    scored = [(score(data, p, require_signature), p) for p in orders]
    valid = [(s, p) for s, p in scored if s >= 0]
    if not valid:
        return None
    valid.sort(key=lambda x: x[0], reverse=True)
    return valid[0][1]


def decode_time(v):
    if v == 0:
        return '0001-01-01 00:00'
    ymd = v & 0xFFFF
    hm = v >> 16
    year_field = (ymd >> 9) & 0x7F
    month = (ymd >> 5) & 0xF
    day = ymd & 0x1F
    hour = (hm >> 8) & 0xFF
    minute = hm & 0xFF
    if not (1 <= month <= 12 and 1 <= day <= 31 and hour <= 23 and minute <= 59):
        return '????-??-?? ??:??'
    year = (2000 + year_field) if year_field < 40 else (1900 + year_field)
    return f'{year:04d}-{month:02d}-{day:02d} {hour:02d}:{minute:02d}'


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('command', choices=['check'])
    parser.add_argument('image')
    parser.add_argument('--order', choices=['auto', 'dos33', 'prodos'], default='auto')
    parser.add_argument('--no-bitmap', action='store_true')
    args = parser.parse_args()

    try:
        with open(args.image, 'rb') as f:
            magic = f.read(2)
        opener = gzip.open if magic == b'\x1f\x8b' else open
        with opener(args.image, 'rb') as f:
            data = f.read()
    except OSError as exc:
        print(f'ERROR: {exc}', file=sys.stderr)
        return 2

    prodos = detect(data, args.order)
    if prodos is None:
        print('ERROR: not a valid SOS/ProDOS filesystem in either sector order')
        return 1
    if len(data) % BLOCK:
        print('ERROR: image size is not a multiple of 512')
        return 1

    errors = []
    used = set()
    total_blocks_image = len(data) // BLOCK
    header_block = read_block(data, 2, prodos)
    h = 4
    vol_name = header_block[h + 1:h + 1 + (header_block[h] & 0xF)].decode('ascii')
    el = header_block[h + 0x1F]
    epb = header_block[h + 0x20]
    declared_root = struct.unpack_from('<H', header_block, h + 0x21)[0]
    bitmap_block = struct.unpack_from('<H', header_block, h + 0x23)[0]
    total_blocks = struct.unpack_from('<H', header_block, h + 0x25)[0]
    marker = header_block[h + 0x10]
    vol_created = decode_time(struct.unpack_from('<I', header_block, h + 0x18)[0])
    vol_modified = decode_time(struct.unpack_from('<I', header_block, h + 0x12)[0])
    bitmap_blocks = (total_blocks + 4095) // 4096
    first_free = bitmap_block + bitmap_blocks
    if total_blocks < 8 or total_blocks > total_blocks_image:
        errors.append(f'bad total blocks {total_blocks}')
    if el < 39 or epb < 1 or 4 + el * epb > BLOCK:
        errors.append(f'bad directory geometry entry_len={el} entries_per_block={epb}')
    for b in range(min(first_free, total_blocks)):
        used.add(b)

    def check_range(blocks, label):
        for b in blocks:
            if b < 2 or b >= total_blocks or b >= total_blocks_image:
                errors.append(f'{label}: block {b} out of range')
            elif b in used:
                errors.append(f'{label}: block {b} overlaps another allocation')
            else:
                used.add(b)

    def read_content(entry, path):
        st = entry['storage']
        key = entry['key']
        size = entry['eof']
        logical = (size + 511) // 512
        result = bytearray()

        def copy_block(blk):
            if blk == 0:
                result.extend(bytes(min(512, size - len(result))))
                return
            check_range([blk], path)
            raw = read_block(data, blk, prodos) if 0 < blk < total_blocks else None
            if raw is None:
                errors.append(f'{path}: unreadable data block {blk}')
                raw = bytes(512)
            result.extend(raw)

        if st == 1:
            check_range([key], path)
            raw = read_block(data, key, prodos) if 0 <= key < total_blocks else None
            if raw is None:
                errors.append(f'{path}: unreadable seedling block {key}')
                raw = bytes(512)
            result.extend(raw)
        elif st == 2:
            check_range([key], path)
            idx = read_block(data, key, prodos) if 0 <= key < total_blocks else None
            if idx is None:
                errors.append(f'{path}: unreadable sapling index {key}')
                idx = bytes(512)
            for i in range(min(256, logical)):
                ptr = idx[i] | (idx[256 + i] << 8)
                copy_block(ptr)
        elif st == 3:
            check_range([key], path)
            master = read_block(data, key, prodos) if 0 <= key < total_blocks else None
            if master is None:
                errors.append(f'{path}: unreadable tree master {key}')
                master = bytes(512)
            for chunk in range(128):
                if len(result) >= size:
                    break
                iblk = master[chunk] | (master[256 + chunk] << 8)
                if iblk == 0:
                    result.extend(bytes(min(128 * 1024, size - len(result))))
                    continue
                check_range([iblk], path)
                idx = read_block(data, iblk, prodos) if 0 <= iblk < total_blocks else None
                if idx is None:
                    errors.append(f'{path}: unreadable tree index {iblk}')
                    idx = bytes(512)
                for i in range(256):
                    if len(result) >= size:
                        break
                    ptr = idx[i] | (idx[256 + i] << 8)
                    copy_block(ptr)
        else:
            errors.append(f'{path}: unsupported storage type {st}')
        result = bytes(result[:size])
        if len(result) != size:
            errors.append(f'{path}: short data {len(result)} != {size}')
        return result

    printed = []

    def walk(first_block, is_root, path, expected_count, parent_block, parent_slot):
        blk = first_block
        seen = set()
        active = 0
        prev_expected = 0
        first = True
        while blk != 0:
            if blk < 2 or blk >= total_blocks or blk >= total_blocks_image:
                errors.append(f'{path or "/"}: directory block {blk} out of range')
                break
            if blk in seen:
                errors.append(f'{path or "/"}: directory block loop at {blk}')
                break
            seen.add(blk)
            raw = read_block(data, blk, prodos)
            if raw is None:
                errors.append(f'{path or "/"}: unreadable directory block {blk}')
                break
            used.add(blk)
            prev, nxt = struct.unpack_from('<HH', raw, 0)
            if prev != prev_expected:
                errors.append(f'{path or "/"}: directory prev {prev} != {prev_expected} at block {blk}')
            if is_root and first:
                start = 4 + el
                count = epb - 1
            elif not is_root and first:
                start = 4 + el
                count = epb - 1
            else:
                start = 4
                count = epb
            for i in range(count):
                off = start + i * el
                if off + 39 > BLOCK:
                    break
                b0 = raw[off]
                if b0 == 0:
                    continue
                st = b0 >> 4
                nl = b0 & 0xF
                name = raw[off + 1:off + 1 + nl].decode('ascii', 'replace')
                if not (1 <= nl <= 15):
                    errors.append(f'{path}: entry with bad name length {nl}')
                    continue
                key = struct.unpack_from('<H', raw, off + 17)[0]
                blocks_used = struct.unpack_from('<H', raw, off + 19)[0]
                eof = raw[off + 21] | (raw[off + 22] << 8) | (raw[off + 23] << 16)
                created = struct.unpack_from('<I', raw, off + 24)[0]
                ftype = raw[off + 16]
                access = raw[off + 30]
                aux = struct.unpack_from('<H', raw, off + 31)[0]
                modified = struct.unpack_from('<I', raw, off + 33)[0]
                child = (path + '/' + name) if path else name
                active += 1
                if st == 0xD:
                    check_range([key], child + ' dir')
                    head = read_block(data, key, prodos) if 0 <= key < total_blocks else None
                    if head is None:
                        errors.append(f'{child}: unreadable directory key {key}')
                        continue
                    sh = 4
                    if (head[sh] >> 4) != 0xE:
                        errors.append(f'{child}: subdir header storage {(head[sh] >> 4):x}')
                    if head[sh + 0x10] not in (0x75, 0x76):
                        errors.append(f'{child}: bad subdir magic ${head[sh + 0x10]:02x}')
                    sub_el = head[sh + 0x1F]
                    sub_epb = head[sh + 0x20]
                    sub_count = struct.unpack_from('<H', head, sh + 0x21)[0]
                    p_ptr = struct.unpack_from('<H', head, sh + 0x23)[0]
                    p_slot = head[sh + 0x25]
                    p_len = head[sh + 0x26]
                    if sub_el != el or sub_epb != epb:
                        errors.append(f'{child}: subdir geometry differs')
                    if p_ptr != blk or p_slot != (i + (2 if first else 1)) or p_len != el:
                        errors.append(f'{child}: parent fields ptr={p_ptr}/{blk} '
                                      f'slot={p_slot}/{i + (2 if first else 1)} len={p_len}/{el}')
                    printed.append((path + '/' + name + '/', f'DIR blocks={blocks_used} mode={"755" if access & 2 else "555"}',
                                    f'created={decode_time(created)}'))
                    walk(key, False, child, sub_count, blk, i + 1)
                elif st in (1, 2, 3):
                    entry = {'storage': st, 'key': key, 'eof': eof}
                    content = read_content(entry, child)
                    sha = hashlib.sha256(content).hexdigest()
                    mode = '644' if access & 2 else '444'
                    printed.append((child, f'type=${ftype:02X} aux=${aux:04X} size={len(content)} '
                                           f'mode={mode} created={decode_time(created)} mod={decode_time(modified)}',
                                    sha))
                else:
                    errors.append(f'{child}: unsupported storage ${st:x}')
            prev_expected = blk
            blk = nxt
            first = False

    walk(2, True, '', declared_root, 0, 0)

    if not args.no_bitmap and 0 <= bitmap_block < total_blocks_image:
        bm = bytearray()
        for b in range(bitmap_blocks):
            blk_raw = read_block(data, bitmap_block + b, prodos)
            if blk_raw is None:
                errors.append(f'bitmap block {bitmap_block + b} unreadable')
                break
            bm += blk_raw
        if len(bm) >= (total_blocks + 7) // 8:
            for b in range(total_blocks):
                is_free = bool((bm[b >> 3] >> (7 - (b & 7))) & 1)
                should_free = b not in used
                if is_free != should_free:
                    errors.append(f'bitmap mismatch at block {b}: bitmap={"free" if is_free else "used"} '
                                  f'expected={"free" if should_free else "used"}')

    print(f"order={'prodos' if prodos else 'dos33'} volume={vol_name} blocks={total_blocks} "
          f"epb={epb} marker=${marker:02x} created={vol_created} modified={vol_modified} image={len(data)}")
    for p, info, extra in printed:
        print(f'  {p} {info} sha256={extra}')
    for err in errors:
        print(f'ERROR: {err}')
    if errors:
        print(f'FAILED: {len(errors)} error(s)')
        return 1
    print('OK')
    return 0


if __name__ == '__main__':
    sys.exit(main())
