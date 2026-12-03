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

## References

- `farid1991/seftool` `src/emp/v3/babe.c` / `babe.h` (GPL-2.0) — struct,
  validation and block walk.
- Sample: `archive.org/details/k750i_r1ca021_red49_vodafone`.
- Note: the filesystem inside `.fbn` is Sony Ericsson `semcfs`; no public
  reader exists (FAR plugins use OBEX to the phone, `SEFStool`+`main2raw` are
  closed). This plugin exposes the raw blocks.
