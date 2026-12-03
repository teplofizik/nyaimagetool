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

## semcfs (FS image version 26)

`semcfs` is the DB2020 filesystem inside the `.fbn` FS payload. It is a small
software FTL over plain FAT12/FAT16 volumes: blocks are relocated through map
blocks, the filesystem itself is untouched.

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

## References

- `farid1991/seftool` `src/emp/v3/babe.c` / `babe.h` (GPL-2.0) — BABE struct,
  validation and block walk.
- `archive.org/details/se-nse-collection-of-sonyericsson-software` —
  `main2raw.exe`, `SEFStool4.exe` v4.7, `SEFSTool.exe` v1.1.
- Sample: `archive.org/details/k750i_r1ca021_red49_vodafone`.
- K750/K800 service packages; corpus samples listed in `README.md`.
