# Sony Ericsson BABE (`.mbn` / `.fbn`)

Container for A1/A2 platform firmware (K750, K800, W800, ...). Little-endian.

## Header (0x380 bytes for version 3/4)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x000 | u16 | signature `0xBEBA` (bytes `BA BE`) |
| 0x002 | u8 | unknown |
| 0x003 | u8 | version (2..4) |
| 0x004 | u32 | color: `0` red, `0x60` brown |
| 0x008 | u32 | platform (chip id: DB2000 `0x10000`, DB2010 `0x100000`, ...) |
| 0x00C | u32 | z1 |
| 0x010 | u32 | cid (49 / 0xDEFE ...) |
| 0x014 | u32 | clr = `0xC1` |
| 0x018 | u32[9] | `0xFFFFFFFF` |
| 0x03C | u8[488] | certificate area |
| 0x224 | u32 | prologue start |
| 0x228 | u32 | prologue size 1 |
| 0x22C | u32 | prologue size 2 |
| 0x230 | u32[4] | unknown |
| 0x240 | u8[128] | hash 1 |
| 0x2C0 | u32 | flags |
| 0x2E4 | u32 | payload start |
| 0x2E8 | u32 | block count |
| 0x2EC | u32 | payload size |
| 0x2F0 | u32 | flags 2 |
| 0x300 | u8[128] | hash 2 |

`version <= 2` uses a fixed `0x480`-byte header.

## Block table

After the header: `block_count` hash entries of 1 byte (version <= 3) or 20
bytes of SHA-1 (version 4), then the blocks:

```
u32 load address
u32 size
u8  data[size]
```

The samples end exactly at EOF.

## Samples (K750 R1CA021)

| File | Size | Blocks | First addresses |
|------|------|--------|-----------------|
| `main/K750_..._RED49.mbn` | 18 179 251 | 285 | `0x44020000`, `0x44020EE0`, `0x44022400` |
| `fs/K750_..._RED49.fbn` | 5 245 533 | 81 | `0x45400000`, `0x45410000`, `0x45420000` (semcfs) |
| `restore/R1CA021_...` | 263 076 | 4 | `0x44140000`, `0x44150000`, ... |

The FBN addresses match the DOSE configuration text inside the MBN
(`semcfs/seg0=start:0x45400000 ...`).

## semcfs (DB2010 v23, DB2020 v26, DB3150)

`semcfs` is the Sony Ericsson filesystem inside the `.fbn` FS payload. It is a
small software FTL over plain FAT12/FAT16 volumes: blocks are relocated through
map/log records, the filesystem itself is untouched.

- DB2020 (`0x001A`, v26) uses 0x1000-byte blocks and the map table below.
- DB2010 (`0x0017`, v23) uses 0x400-byte blocks and the trailing-header log
  described at the end of this document.
- DB3150 (A2, K850/W910) has no FS header; it uses the same map blocks with
  0-based values stored after the data blocks (see the last section).

## semcfs version 26 (DB2020)

### Header (at the start of the segment)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x000 | u16 | `0x0003` |
| 0x002 | u16 | version (`0x001A` = 26) |
| 0x008 | u32 | segment count |
| 0x010 + i*0x20 | u32 | segment start address |
| 0x018 + i*0x20 | u32 | segment end address |
| 0x024 + i*0x20 | u16 | fs block size (`0x1000`) |
| 0x02A + i*0x20 | u16 | type |

Only the first segment carries the FS payload in the samples (32 MB).

### Map blocks

A map block starts at a `fs_block` boundary:

```
0x00 u32 magic  = 0x0019DADF   (DF DA 19 00)
0x04 u32 const  = 0x0AD398D7
0x08 u32 unknown / generation
0x0C u32 map id
0x10 u32 entry count hint
0x14 u32 zero
0x18 u32 entries[960]          (0x40xxxxxx logical, 0x03FFFFFF unused)
```

Each entry is a **1-based logical block number** (`0x40xxxxxx`) or an unused
marker. The entry index is the **physical block** in the segment, in table
order (unused entries do not consume a physical block).

### Normalization

1. Find map blocks at every `fs_block` boundary (`0x1000`).
2. Collect entries for map ids `0..max_id`. Missing ids read from offset 0
   (the FS header); their entries are unused and only advance the physical
   counter. This quirk matches SEFStool v4.7 exactly.
3. Let `B` be the entry count of the last map and `S` the number of blocks in
   the segment. `T = ceil(S / B) * B`.
4. For entry `i`:
   - if `i < T`, source block = `i`;
   - else source block = `S + i - T` (wrap to the segment start).
5. Copy the source block to logical block `(value & 0xFFFFFF) - 1`.
6. Scan the result for FAT boot sectors (`0x55AA` at +0x1FE, valid BPB). Each
   boot sector starts a partition; the volume size is
   `total_sectors * bytes_per_sector`.

The K800 R8BF003 image has 5 maps (ids 9, 0, 1, 2, 3), 8192 physical blocks,
a 96 833 536-byte logical image and 5 partitions:

| # | Type | Boot offset | Size |
|---|------|-------------|------|
| 1 | FAT16 | `0x002E00` | 89 997 824 |
| 2 | FAT12 | `0x55D7E00` | 2 044 416 |
| 3 | FAT12 | `0x57CBE00` | 1 839 616 |
| 4 | FAT12 | `0x598DE00` | 2 863 616 |
| 5 | FAT16 | `0x5C49E00` | 61 952 |

Our normalized image matches the one written by SEFStool v4.7 byte-for-byte.

## semcfs version 23 (DB2010)

The v23 FS header starts at the segment start:

| Offset | Type | Meaning |
|--------|------|---------|
| 0x000 | u16 | `0x0003` |
| 0x002 | u16 | version (`0x0017` = 23) |
| 0x004 | u16 | segment count |
| 0x008 | u32 | segment 0 start |
| 0x00C | u32 | segment 0 end |
| 0x010 | u32 | segment 0 type/erase |
| 0x014 | u32 | segment 1 start |
| 0x018 | u32 | segment 1 end |
| 0x01C | u32 | segment 1 type/erase |

The FS payload is a log of 0x400-byte data blocks. **Every data block is
followed by a 4-byte header**: high 16 bits `0xAA00`, low 16 bits the FAT block
number. A scan is:

```
fc = 0
while fc + 0x404 <= size:
    h = u32(data, fc + 0x400)
    if (h >> 16) == 0xAA00:
        map[h & 0xFFFF] = fc      # logical FAT block -> data offset
        fc += 0x404
    else:
        fc += 4                   # alignment marker / trailer
```

The K750 R1CA021 log has 5077 entries. Rebuilding the flat image is simply
`flat[block * 0x400] = record data`; the FAT volumes are then searched at every
0x200 boundary (`EB`/`E9` + `55AA` + a valid BPB), exactly like a raw disk.

The K750 root FAT16 volume starts at 0x2C00 (block `0xB`), its root directory
is at block `0x5B`, and cluster 2 maps to block `0x6B`. The v23 root contains
`TPA`, `IFS`, `SYSTEM`, `SMSDATA`; SEFSTool v1.1 extracts 395 files from it.

Partitions are **not** block-aligned: the partition table stores a first-sector
offset in 512-byte units. The IFS volume therefore starts at `0x2910A00`
(block `0xA442` + 0x200), not at a block boundary; the same holds for the WAP
and SMSDATA volumes. Scanning only block starts sees the root FAT16 and misses
them, so the flat image is required.

The K750 FAT16 boot is at `0x4F9B4C` in `FSbloks.bin`; its root directory is
`0x4F9748` and the TPA directory is `0x4F9344`.

## semcfs DB3150 (A2, K850/W910)

DB3150 keeps the BABE magic (`BA BE`) but uses **version 0**, platform
`0x00000200` and a **0x2880-byte header**. The header is followed by
`(u32 load address, u32 size, data)` blocks; the block count is not stored in
the header, so the table is followed until EOF. K850 R1FA035 has 473 blocks of
`0x10000` from `0x63340000`.

There is **no separate semcfs header**. The payload itself is the logical flash
image, and the map blocks are stored at its end:

```
0x00 u32 magic  = 0x0019DADF
0x04 u32 const  = 0x0AD398D7
0x08 u32 unknown / generation
0x0C u32 map id
0x10 u32 entry count hint
0x14 u32 zero
0x18 u32 entries[960]
```

The map layout is the same as v26, with two differences:

- values are **0-based** (`value & 0xFFFFFF` is the logical block, not +1);
- unused entries are `0x01FFFFFF` (`& 0xFFFFFF == 0xFFFFFF`).

Physical block index = running counter of used entries in map order; the maps
themselves immediately follow the data blocks. For K850: 21 maps (ids 0..20),
7485 used entries, 0x1000 block size, logical image 77 303 808 bytes
(max logical block `0x49B8`). The root FAT16 is at offset `0xE00`
(label `PHONE`, 70 488 576 bytes) and contains `TPA`, `SYS`, `BOOT`, `IFS`,
`SYSTEM`; 4 further FAT volumes follow at `0x433AE00` … `0x49ACE00`.

The FAT importer must tolerate vendor filesystems where a directory attribute
points to file data, and must not follow back-links forever: NyaFs rejects
non-root directories without a leading `.` entry and tracks directory clusters
during import.

## References

- `farid1991/seftool` `src/emp/v3/babe.c` / `babe.h` (GPL-2.0) — BABE struct,
  validation and block walk.
- `archive.org/details/se-nse-collection-of-sonyericsson-software` —
  `main2raw.exe`, `SEFStool4.exe` v4.7, `SEFSTool.exe` v1.1.
- Sample: `archive.org/details/k750i_r1ca021_red49_vodafone`.
- K750/K800 service packages; corpus samples listed in `README.md`.
