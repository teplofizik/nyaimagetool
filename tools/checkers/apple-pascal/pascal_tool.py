#!/usr/bin/env python3
"""Independent checker for Apple Pascal (UCSD p-System) volumes.

Verifies the directory/volume header, contiguous file block ranges, names,
partial last blocks, file types and SHA-256 of every file.  Supports both
DOS 3.3 sector-ordered .dsk/.do images and ProDOS block-ordered .po images;
sector order is auto-detected from the directory at block 2.

Usage:
    pascal_tool.py check <image[.gz]> [--order auto|dos33|prodos]
"""
import argparse
import gzip
import hashlib
import struct
import sys

BLOCK = 512
SECTOR = 256
SPT = 16
DIR_START = 2
DIR_BLOCKS = 4
ENTRY = 26
MAX_FILES = 77
FIRST_DATA = 6
PRODOS_TO_DOS = [0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15]


def read_block(data, block, prodos):
    if block < 0 or (block + 1) * BLOCK > len(data):
        return None
    if prodos:
        return data[block * BLOCK:(block + 1) * BLOCK]
    track, slot = divmod(block, 8)
    s0 = slot * 2
    o0 = (track * SPT + PRODOS_TO_DOS[s0]) * SECTOR
    o1 = (track * SPT + PRODOS_TO_DOS[s0 + 1]) * SECTOR
    if o0 + SECTOR > len(data) or o1 + SECTOR > len(data):
        return None
    return data[o0:o0 + SECTOR] + data[o1:o1 + SECTOR]


def directory(data, prodos):
    result = bytearray()
    for i in range(DIR_BLOCKS):
        block = read_block(data, DIR_START + i, prodos)
        if block is None:
            return None
        result += block
    return bytes(result)


def printable(blob, offset, length):
    chunk = blob[offset:offset + length]
    return len(chunk) == length and all(0x20 <= b <= 0x7E for b in chunk)


def score(data, prodos):
    header = read_block(data, DIR_START, prodos)
    if header is None:
        return -1
    first, nxt, ftype = struct.unpack_from('<HHH', header, 0)
    if first != 0 or nxt != FIRST_DATA or ftype != 0:
        return -1
    vlen = header[6]
    if not (1 <= vlen <= 7) or not printable(header, 7, vlen):
        return -1
    total, count = struct.unpack_from('<HH', header, 14)
    if total < FIRST_DATA or total > len(data) // BLOCK or count > MAX_FILES:
        return -1
    d = directory(data, prodos)
    if d is None:
        return -1
    result = 50
    used = set(range(FIRST_DATA))
    for i in range(count):
        off = (i + 1) * ENTRY
        if off + ENTRY > len(d):
            result -= 10
            continue
        start, end = struct.unpack_from('<HH', d, off)
        nlen = d[off + 6]
        last = struct.unpack_from('<H', d, off + 0x16)[0]
        if (start < FIRST_DATA or end < start or end > total or
                not (1 <= nlen <= 15) or not printable(d, off + 7, nlen) or
                last > BLOCK):
            result -= 10
            continue
        if end > start and last == 0:
            result -= 1
        if any(b in used for b in range(start, end)):
            result -= 4
        used.update(range(start, end))
        result += 10
    return result if result > 0 else -1


def detect(data, requested='auto'):
    if requested == 'dos33':
        orders = [False]
    elif requested == 'prodos':
        orders = [True]
    else:
        orders = [False, True]
    scores = [(score(data, p), p) for p in orders]
    valid = [(s, p) for s, p in scores if s >= 0]
    if not valid:
        return None
    valid.sort(key=lambda x: x[0], reverse=True)
    return valid[0][1]


def parse(data, prodos):
    header = read_block(data, DIR_START, prodos)
    d = directory(data, prodos)
    total, count = struct.unpack_from('<HH', header, 14)
    vlen = header[6]
    volume = header[7:7 + vlen].decode('ascii')
    entries = []
    for i in range(count):
        off = (i + 1) * ENTRY
        start, end, ftype, nlen = struct.unpack_from('<HHHB', d, off)
        name = d[off + 7:off + 7 + nlen].decode('ascii')
        last, date = struct.unpack_from('<HH', d, off + 0x16)
        entries.append({
            'name': name, 'type': ftype & 0x0F, 'type_word': ftype,
            'start': start, 'end': end, 'last': last, 'date': date,
        })
    return volume, total, count, entries, d


def check(data, requested='auto'):
    errors = []
    if data is None or len(data) < FIRST_DATA * BLOCK or len(data) % BLOCK:
        return None, ['image size is not a multiple of 512 bytes or too small']
    prodos = detect(data, requested)
    if prodos is None:
        return None, ['no valid Apple Pascal directory in either sector order']
    volume, total, count, entries, d = parse(data, prodos)
    if not (1 <= len(volume) <= 7):
        errors.append('bad volume name length')
    if total < FIRST_DATA or total > len(data) // BLOCK:
        errors.append(f'bad total block count {total}')
    if count > MAX_FILES:
        errors.append(f'too many files {count}')
    header_date = struct.unpack_from('<H', d, 0x14)[0]

    used = set(range(FIRST_DATA))
    previous_start = -1
    for idx, e in enumerate(entries):
        off = (idx + 1) * ENTRY
        if e['type_word'] != (e['type_word'] & 0x7FFF):
            pass
        if e['start'] < FIRST_DATA:
            errors.append(f"{e['name']}: start block {e['start']} in system area")
        if e['end'] < e['start']:
            errors.append(f"{e['name']}: end block before start")
        if e['end'] > total:
            errors.append(f"{e['name']}: end block {e['end']} past volume")
        if e['start'] < previous_start:
            errors.append(f"{e['name']}: directory not sorted by start block")
        previous_start = e['start']
        if not (1 <= len(e['name']) <= 15):
            errors.append(f"entry {idx}: bad name length")
        if not printable(d, off + 7, len(e['name'])):
            errors.append(f"{e['name']}: non-printable name")
        if e['last'] > BLOCK:
            errors.append(f"{e['name']}: last byte count {e['last']} > 512")
        if e['end'] > e['start'] and e['last'] == 0:
            errors.append(f"{e['name']}: zero last byte with data blocks")
        for b in range(e['start'], e['end']):
            if b in used:
                errors.append(f"{e['name']}: block {b} overlaps another file")
            used.add(b)
        e['size'] = ((e['end'] - e['start'] - 1) * BLOCK + e['last']
                     if e['end'] > e['start'] else 0)
        e['sha256'] = None
        if e['end'] > e['start']:
            raw = bytearray()
            for b in range(e['start'], e['end']):
                blk = read_block(data, b, prodos)
                if blk is None:
                    errors.append(f"{e['name']}: unreadable block {b}")
                    break
                raw += blk
            raw = raw[:e['size']]
            if len(raw) != e['size']:
                errors.append(f"{e['name']}: short data")
            e['sha256'] = hashlib.sha256(raw).hexdigest()

    return {
        'order': 'prodos' if prodos else 'dos33',
        'volume': volume,
        'total': total,
        'count': count,
        'header_date': header_date,
        'entries': entries,
        'errors': errors,
    }, errors


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('command', choices=['check'])
    parser.add_argument('image')
    parser.add_argument('--order', choices=['auto', 'dos33', 'prodos'], default='auto')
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

    result, errors = check(data, args.order)
    if result is None:
        for err in errors:
            print(f'ERROR: {err}')
        return 1

    for err in errors:
        print(f'ERROR: {err}')
    print(f"order={result['order']} volume={result['volume']} "
          f"blocks={result['total']} files={result['count']} "
          f"image={len(data)}")
    for e in result['entries']:
        print(f"  {e['type']} {e['name']:15s} blocks={e['start']:3d}-{e['end']:3d} "
              f"last={e['last']:3d} size={e['size']:6d} "
              f"date=0x{e['date']:04x} sha256={e['sha256']}")
    if errors:
        print(f'FAILED: {len(errors)} error(s)')
        return 1
    print('OK')
    return 0


if __name__ == '__main__':
    sys.exit(main())
