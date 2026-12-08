#!/usr/bin/env python3
"""Build the small NEWDOS/80 HDV fixture from a real FreHD CD image.

The source is `M1 Auto Boot images/newdos25` from FreHDCD.zip: an HDV with
1024 cylinders and 8 heads, whose head 0 holds a 128-cylinder NEWDOS/80 2.5
partition (5-sector granules, 8 granules per lump, directory lump 4).  The
fixture keeps the first 12 cylinders of head 0 (enough for the directory and
every file), updates the PDRIVE slot and the HDV header, and marks the GAT
bytes beyond the new lump count as filler.

Usage: make_newdos80_hdv_fixture.py <source-hdv> <output.hdv> [cylinders]
"""

import sys

SOURCE = 256
SECTOR = 256
SPT = 32


def main():
    if len(sys.argv) < 3:
        print(__doc__)
        return 1

    src = open(sys.argv[1], 'rb').read()
    out_path = sys.argv[2]
    cylinders = int(sys.argv[3]) if len(sys.argv) > 3 else 12

    heads = src[26] or ((src[29] or 256) // SPT)
    if heads < 1:
        raise SystemExit('source HDV has no heads')

    def sec(c, h, s):
        off = SOURCE + ((c * heads + h) * SPT + s) * SECTOR
        return src[off:off + SECTOR]

    # Head 0, cylinders 0..N-1.
    data = b''.join(sec(c, 0, s)
                    for c in range(cylinders) for s in range(SPT))

    header = bytearray(src[:SOURCE])
    header[0:2] = b'\x56\xCB'
    header[2] = 0x10
    header[4] = 1
    header[6] = 0
    header[26] = 1
    header[27] = cylinders & 0xFF
    header[28] = (cylinders >> 8) & 0xFF
    header[29] = SPT

    # PDRIVE slot 0: 16 bytes at cylinder 0, head 0, sector 2.
    pdrive_off = 2 * SECTOR
    slot = bytearray(data[pdrive_off:pdrive_off + 16])
    spg = slot[3]
    gpl = slot[5]
    slot[1] = (cylinders * SPT + spg * gpl - 1) // (spg * gpl)  # lump count
    slot[11] = cylinders // 8
    slot[14] = cylinders & 0xFF
    slot[15] = (cylinders >> 8) & 0xFF
    data = bytearray(data)
    data[pdrive_off:pdrive_off + 16] = slot
    # Only slot 0 describes a partition in the fixture.
    data[pdrive_off + 16:pdrive_off + 160] = b'\x00' * (160 - 16)

    # GAT at directory lump 4: fill everything past the new lump count.
    dir_lump = data[2]
    dir_sector = dir_lump * spg * gpl
    gat_off = dir_sector * SECTOR
    lump_count = slot[1]
    for i in range(lump_count, 0xCB):
        data[gat_off + i] = 0xFF
    # The last (partial) lump: the granules past the partition are used; keep
    # the allocation bits that the real directory already set.
    total_sectors = cylinders * SPT
    last_start = (lump_count - 1) * spg * gpl
    real_granules = (total_sectors - last_start + spg - 1) // spg
    missing_mask = ((1 << gpl) - 1) ^ ((1 << real_granules) - 1)
    data[gat_off + lump_count - 1] |= missing_mask

    open(out_path, 'wb').write(bytes(header) + bytes(data))
    print('Wrote %s: %d cylinders, %d bytes' % (out_path, cylinders,
                                                len(header) + len(data)))
    return 0


if __name__ == '__main__':
    sys.exit(main())
