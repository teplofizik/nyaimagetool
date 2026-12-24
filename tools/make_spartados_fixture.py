#!/usr/bin/env python3
"""Generate a synthetic SpartaDOS 2/3 .atr disk image fixture.

Layout (128-byte sectors, 720 sectors, 16-byte ATR header):
  sector 1-3   boot sectors (boot info in sector 1, version $20)
  sector 4     free-sector bitmap (bit set = free; bits numbered by sector)
  sector 5     root directory sector map
  sector 6     root directory data (header + 4 entries)
  sector 7/8   HELLO.TXT map/data ("hello")
  sector 9/10  SPARSE.BIN map/data (128 bytes 'A' + 64-byte hole via sector 0)
  sector 11/12 SUB directory map/data (header + locked INNER.BIN "abc" +
               deleted OLD.BIN entry)
  sector 13/14 SUB/INNER.BIN map/data
  sector 15..77 BIG.BIN data (63 sectors)
  sector 78/79 BIG.BIN sector maps (first map has 62 data sectors, next map 1)

Directory entries are 23 bytes: status, map u16 LE, size u24 LE, name[8],
ext[3], day, month, two-digit year, hour, minute, second.

Run from repo root:
    python tools/make_spartados_fixture.py
"""
import gzip
import os

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'spartados', 'spartados-test.atr.gz')

SECTOR_SIZE = 128
SECTOR_COUNT = 720
ATR_HEADER = 16


def u16(v):
    return bytes((v & 0xFF, (v >> 8) & 0xFF))


def u24(v):
    return bytes((v & 0xFF, (v >> 8) & 0xFF, (v >> 16) & 0xFF))


def entry(status, map_no, length, name, ext='', day=0, month=0, year=0,
          hour=0, minute=0, second=0):
    e = bytearray(23)
    e[0] = status
    e[1:3] = u16(map_no)
    e[3:6] = u24(length)
    nm = name.encode('ascii')
    ex = ext.encode('ascii')
    e[6:14] = nm.ljust(8, b' ')[:8]
    e[14:17] = ex.ljust(3, b' ')[:3]
    e[17:23] = bytes((day, month, year, hour, minute, second))
    return bytes(e)


def main():
    image = bytearray(ATR_HEADER + SECTOR_COUNT * SECTOR_SIZE)

    def sector(n):
        off = ATR_HEADER + (n - 1) * SECTOR_SIZE
        return off

    def put_sector(n, data):
        assert len(data) <= SECTOR_SIZE
        off = sector(n)
        image[off:off + SECTOR_SIZE] = b'\x00' * SECTOR_SIZE
        image[off:off + len(data)] = data

    # ATR header: magic, paragraphs low, sector size, paragraphs high.
    paragraphs = SECTOR_COUNT * SECTOR_SIZE // 16
    image[0:2] = b'\x96\x02'
    image[2:4] = u16(paragraphs & 0xFFFF)
    image[4:6] = u16(SECTOR_SIZE)
    image[6:8] = u16((paragraphs >> 16) & 0xFFFF)

    # Boot sector (sector 1). Keep the JMP $0680 boot signature at byte 7.
    boot = bytearray(SECTOR_SIZE)
    boot[0:9] = bytes((0x00, 0x01, 0x40, 0x06, 0x41, 0x06, 0x4C, 0x80, 0x06))
    boot[0x09:0x0B] = u16(5)              # root directory sector map
    boot[0x0B:0x0D] = u16(SECTOR_COUNT)   # total sectors
    boot[0x0D:0x0F] = u16(641)            # free sectors (80..720)
    boot[0x0F] = 1                        # bitmap sector count
    boot[0x10:0x12] = u16(4)              # first bitmap sector
    boot[0x12:0x14] = u16(80)             # data allocation hint
    boot[0x14:0x16] = u16(80)             # directory allocation hint
    boot[0x16:0x1E] = b'TESTDISK'         # volume name (8 chars)
    boot[0x1E] = 40                       # tracks
    boot[0x1F] = 0x80                     # sector size code: 128 bytes
    boot[0x20] = 0x20                     # SpartaDOS 2/3 format version
    put_sector(1, boot)

    # Bitmap: sectors 1..79 used (0), sectors 80..720 free (1).
    bitmap = bytearray(SECTOR_SIZE)
    for n in range(80, SECTOR_COUNT + 1):
        bitmap[n // 8] |= 0x80 >> (n % 8)
    put_sector(4, bitmap)

    def map_sector(data_sectors, prev=0, nxt=0):
        m = bytearray(SECTOR_SIZE)
        m[0:2] = u16(nxt)
        m[2:4] = u16(prev)
        for i, s in enumerate(data_sectors):
            m[4 + i * 2:6 + i * 2] = u16(s)
        return bytes(m)

    # Root directory map + data.
    put_sector(5, map_sector([6]))
    root_entries = [
        entry(0x28, 0, 115, 'MAIN', day=24, month=11, year=26,
              hour=12, minute=0, second=0),  # own header, parent map=0
        entry(0x08, 7, 5, 'HELLO', 'TXT', 24, 11, 26, 12, 34, 56),
        entry(0x08, 9, 192, 'SPARSE', 'BIN', 24, 11, 26, 12, 35, 0),
        entry(0x28, 11, 69, 'SUB', day=24, month=11, year=26,
              hour=12, minute=36, second=0),
        entry(0x08, 78, 8064, 'BIG', 'BIN', 24, 11, 26, 12, 37, 0),
    ]
    root = b''.join(root_entries)
    assert len(root) == 115
    put_sector(6, root)

    # HELLO.TXT
    put_sector(7, map_sector([8]))
    put_sector(8, b'hello')

    # SPARSE.BIN: 128 bytes of 'A' then a 64-byte hole (sector 0).
    put_sector(9, map_sector([10, 0]))
    put_sector(10, b'A' * 128)

    # SUB directory: own header (parent map=root 5), locked INNER.BIN, deleted entry.
    put_sector(11, map_sector([12]))
    sub = b''.join([
        entry(0x28, 5, 69, 'SUB', day=24, month=11, year=26,
              hour=12, minute=36, second=0),
        entry(0x09, 13, 3, 'INNER', 'BIN', 24, 11, 26, 12, 38, 0),
        entry(0x18, 0, 0, 'OLD', 'BIN', 24, 11, 26, 12, 39, 0),
    ])
    assert len(sub) == 69
    put_sector(12, sub)

    put_sector(13, map_sector([14]))
    put_sector(14, b'abc')

    # BIG.BIN: 63 data sectors=8064 bytes, two sector maps (62+1 entries).
    for n in range(15, 78):
        put_sector(n, bytes(((n * 7 + i * 3 + 1) & 0xFF) for i in range(SECTOR_SIZE)))
    put_sector(78, map_sector(list(range(15, 77)), prev=0, nxt=79))
    put_sector(79, map_sector([77], prev=78, nxt=0))

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(image)
    print('wrote', OUT, 'bytes', os.path.getsize(OUT), 'image', len(image))


if __name__ == '__main__':
    main()
