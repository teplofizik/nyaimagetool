# Old phone firmware formats (Sony Ericsson / Motorola / Nokia)

Exploration notes from 2026-12-03. Sony Ericsson (BABE/semcfs), Motorola P2K
SBF and Nokia NBU are now implemented; the public references are
`farid1991/seftool`, SBF-Recalc 1.0.1 and `jdsn/nbuexplorer`. The remaining
Nokia/SE/Symbian variants are research only.

## Sony Ericsson (A1 platform, e.g. K750)

Sample: `archive.org/details/k750i_r1ca021_red49_vodafone`
(`k750i_r1ca021_red49_vodafone.zip`, 30 MB) contains a full service package:

```
main/K750_R1CA021_MAIN_EU_2_CL_RED49.mbn      18 179 251 B  (main firmware)
fs/K750_R1CA021_FS_VFE_1_RED49.fbn             5 245 533 B  (filesystem image)
restore/R1CA021_CXC1250035_EU_2_CL                263 076 B  (restore image)
custpacks/VFE_*/*.zip                          ~2-4 MB each (operator content)
```

All three binaries share the same header (little-endian):

```
0x00  u16 0xBABE ("BABE")   0x02 u16 0x0003 (version)
0x04  u32 0 / 0x60          (differs for the restore image)
0x08  u32 0x00100000        (1 MiB, load/section size?)
0x0C  u32 0x20              (32)
0x10  u32 0x31 / 0xDEFE     (entry or id)
0x14  u32 0xC1              (193)
...   0xFF padding up to 0x224
0x224 payload (raw ARM flash image)
```

Inside the payload, around 0x4E6 (MBN) / 0x3CB (restore), there is a plain-text
**DOSE configuration** block:

```
DOSE Configuration
krn/phys_mem/RAM/1=base:0x4c000000 size:8M
krn/log_mem/RAM=base:0x4c000000 size:8M mapping_type:SASE
krn/log_mem/NOR_SASE=base:0x44000000 size:32M mapping_type:SASE
krn/region/rw=base:0x4c000000 size:0x740000 ...
fam/exec/code1=base:0x44000000 size:0x1800000
semcfs/seg0=start:0x45400000 last:0x45EFFFFF blockSize:1024 type:1
```

`semcfs` is Sony Ericsson's flash filesystem; the `.fbn` is its raw image.

**Tools found** (2026-12-03): `archive.org/details/se-nse-collection-of-sonyericsson-software`
(`SE-NSE.rar`, 127 MB) contains `SE-NSE\Usefull Content\Software\Extract FS\`:
`main2raw.exe` (v2.1, 2006) and `SEFStool4.exe` (v4.7, 2006). Both run on modern
Windows.

- `main2raw` converts BABE to raw and validates our block walk: K750 FS = 81 blocks
  from `0x45400000`, K800 FS = 233 blocks from `0x45E00000`.
- **Working recipe (confirmed):**
  - K750 / W800 (DB2010, FS v23): `SEFSTool.exe <file.fbn> [dest]` — the **2007
    `SEFSTool.exe` is v1.1 and takes the FBN directly, no `main2raw`. It wrote
    `FSbloks.bin` (normalized blocks), `debug.txt` (partition table) and extracted
    **395 files (4.33 MB)** from the K750 R1CA021 FBN into partitions `\` (FAT16,
    41.6 MB), `ifs`, `system`, `smsdata` (FAT12). Pass an explicit destination to
    avoid the `I/O error 53` on the default path.
  - K800 / K790 / K610 / W810 / W550 / W850 / W900 (DB2020, FS v26):
    `main2raw.exe <file.fbn> [512 for W550/W900]`, then `SEFStool4.exe <file.raw>`.
  - `Babe2Raw` mentioned in old tutorials is an alternative to `main2raw` (same
    role); the copy in `14_SEFStool.rar` is `main2raw.exe` v2.1.

- `SEFStool4` parses the FS layer. K800 R8BF003 (FS v26): two segments (32 + 64 MB),
  mount table at fs_block 2, partition type `0x04` = **FAT16**, boot sector at
  `fs_info = 0x2E00`; it wrote a normalized 96 MB image and extracted 428 files
  (12.2 MB) from the FBN. K750 FS **v23 is not supported** by v4.7 (needs an older
  tool version).
- The normalized image at `0x2E00` is a plain FAT16 volume (`MSWIN4.1`, 512 B/sector,
  8 sectors/cluster, 1 FAT, 512 root entries, `0x2AEA1` sectors) and is read by our
  own `fs.fat` (TPA / IFS / SYSTEM). So the filesystem itself is already covered.
- **semcfs map layer decoded** (2026-12-03). Map block at a `0x1000` boundary:
  magic `0x0019DADF`, const `0x0AD398D7`, id @`0x0C`, 960 u32 entries at
  `0x18`. Entry = 1-based logical block (`0x40xxxxxx`) or `0x03FFFFFF`
  unused. The entry index is the physical block; unused entries do not consume
  a physical block. Maps are collected in id order; missing ids read from
  offset 0 (the header). With `B` = entry count of the last map and `S` =
  segment blocks, `T = ceil(S / B) * B`; entries `i >= T` wrap to `S + i - T`.
  Destination block = `(value & 0xFFFFFF) - 1`. The resulting image is scanned
  for FAT boot sectors (5 on K800: root FAT16 + 3 FAT12 + usb FAT16). It
  reproduces `SEFStool4`'s `.fs` **byte-for-byte** (verified with 3424
  marker blocks).

**Implemented**: `image.babe` (`NyaFsSonyEricsson`) parses the BABE header and
exposes the blocks (`blk_<address>`) using the open `farid1991/seftool`
`src/emp/v3/babe.{c,h}` (GPL-2.0): K750 main = 285 blocks at `0x44020000`,
FS = 81 blocks at `0x45400000`, restore = 4 blocks. `image.semcfs` rebuilds
the dense segment, normalizes the FTL and exposes the FAT partitions. K800
FS v26 is fully read (root = partition1; `partition3` = IFS). K750 FS v23 is
also read: 0x400 data blocks followed by a 4-byte `0xAA00 | FAT block`
header; the map is `FAT block → data offset`. The log is flattened into a
block-addressed image and FAT boots are searched at every 0x200 boundary,
because the IFS/WAP/SMSDATA volumes start at odd sectors (root @0x2C00,
IFS @0x2910A00, WAP @0x29BFA00, SMSDATA @0x2A5BC00 — 5 partitions). The
K750 root lists `TPA`/`IFS`/`SYSTEM`/`SMSDATA`; every file extracted by
SEFSTool v1.1 (395) is present across the partitions with identical hashes,
and the largest FAT16 volume is the default.

**K850 / DB3150 (A2)**: real `K850_R1FA035_FS_C-ASIA_RED52.fbn`
(30 947 656 B, `se.tom.ru/firmwares/m/k850/`) is **not** the same as DB2010/DB2020:

- BABE magic `BA BE`, **version 0**, platform `0x200`, header **0x2880**, 473
  blocks of `0x10000` from `0x63340000`; block table runs to EOF.
- No semcfs header: the payload is the logical flash image, map blocks at its end.
  Map magic/const and 960 entries are the same, but values are **0-based**;
  unused is `0x01FFFFFF`. K850: 21 maps, 7485 used entries, logical image
  77 303 808 B, root FAT16 at `0xE00` (`PHONE`, 70 488 576 B).
- `image.semcfs` reads it; default root lists `TPA`/`SYS`/`BOOT`/`IFS`/`SYSTEM`
  and exports 732 files / 357 dirs (26.3 MB). Four more FAT volumes follow at
  `0x433AE00` … `0x49ACE00`.
- The FAT reader needed two robustness fixes: reject non-root directories whose
  first entries are not `.`/`..` (vendor file data behind a directory attribute)
  and stop cyclic/back-linked directory walks (identity set + depth limit).

## Motorola SBF (RSD Lite "Super File")

Samples:

- `archive.org/details/droid-1-firmwares` — 530 MB ZIP with 7 A855 SBFs,
  134-151 MB each (`VZW_A855_*_SW_UPDATE.sbf`).
- `archive.org/details/espoo-u-46.05.40-i-mod-2013-08-13.sbf` — RIZR Z8,
  ZIP 31 MB -> `ESPOO_U_46.05.40I_mod_2013-08-13.sbf` (69 591 043 B).
- `archive.org/details/random-shx` — 362 KB SHX sample (not inspected).

SBF is **not** S-records despite the name. Header layout observed in both
samples:

```
0x000  "Multi-Interface" + zeros (64 bytes)
0x100  "3.50"            (format version)
0x120  "2.00"
0x140  build date string ("Tue August 13 11:35:21 2013")
0x1C0  "Multi-Interface Super File CSF"
0x300  u16 record count, then 0x20-byte records
       data start = 0x300 + count * 0x20 (A855 0x340, Z8 0x4C0)
       payload = P2K code groups, separated by raw/compressed ranges
```

**Additional samples (2026-12-05):** `Motorola_Droid_Archive` on archive.org has
individual A855 SBFs (150 MB) plus a 3.4 MB `recovery-clockwork-2.5.0.1-sholes.sbf`;
the RIZR Z8 package was downloaded too.

**P2K SBF is implemented** (`Plugins/NyaFsMotorola`, `image.sbf`). Real E398
R372_G_0E.20.9ER (29 165 391 B, `motofan.ru/downloads/100782/`) is the reference:

- Header `P2K Superfile`, format `3.00`, build date @`0x140`.
- Code-group header (16 B): `03 02 01 00` @+5, `u24 BE` size @+9,
  `u32 BE` load address @+12, payload @+16.
- Groups are chained with a 13-byte gap and a 12-byte trailer at EOF. The
  parser follows the chain and exposes `ramdld` / `cg_<address>`; sizes and
  offsets match SBF-Recalc's `.smg` output byte-for-byte. E398 groups:
  RAMDLD, CG0+CG1 (one physical block; 200-byte CG0 prefix), CG2, CG3, CG4,
  CG15, CG18.
- `image.sbf` is **read-only**. SBF-Recalc 1.0.1 and Flash & Backup are the
  external oracles; `.smg` files are raw code-group payloads (no wrapper).

**Android/Symbian `Multi-Interface` SBF is implemented** (`image.sbf`, same
plugin). The container is:

```
0x000  "Multi-Interface"
0x1C0  "Multi-Interface Super File CSF"
0x300  u16 record count, then 0x20-byte records
       data start = 0x300 + count * 0x20
```

Record fields (little-endian):

| Offset | Field |
| --- | --- |
| +0x08 | `u16` start address high word |
| +0x0A | `u16` end address low word |
| +0x0C | `u16` end address high word |
| +0x0E | `u16` flags |
| +0x16 | `u16` kind |
| +0x18 | `u16` sub-kind |
| +0x1E | `u16` checksum |

The payload after the table is a sequence of P2K code groups (same 16-byte
header as above), sometimes separated by raw/compressed ranges. A record is
matched to a group when `start >> 16` equals `start_high` and the inclusive
end address equals `(end_high << 16) | end_low`. The plugin exposes the raw
`payload` plus matched `cgN_<address>` groups.

- A855 `recovery-clockwork-2.5.0.1-sholes.sbf` (3 449 759 B): 2/2 records
  matched; group 1 is an `ANDROID!` boot image and its ramdisk is detected as
  the recovery rootfs.
- RIZR Z8 `ESPOO_U_46.05.40I_mod_2013-08-13.sbf` (69 591 043 B): 11/14
  records matched; records 4, 8 and 9 are raw/compressed ranges without a P2K
  group header and stay inside `payload` (metadata is still reported).
- Read-only; `.smg` splitting of the unmatched ranges is not implemented.

## Nokia NBU

**Implemented (`Plugins/NyaFsNokia`, `image.nbu`)**. NBU is a **data backup**
(SMS/MMS, contacts, calendar, files, settings — arbitrary content), not a
firmware container. Binary TOC:

```
0x14  u64 offset -> metadata block
      +0x14  FILETIME (high dword first)
             5 UTF-16 strings: IMEI, model, name, firmware, language
      +0x14  u32 section count
      section entry: 16-byte GUID, u64 offset, u64 length
```

Known section GUIDs (contacts/messages/files/settings/…) are named from
`jdsn/nbuexplorer`; every section is exposed as a lazy `sectionN_<name>` child,
so arbitrary payloads can be extracted. UTF-16LE `BEGIN:VMSG` backups (as in
`radiand/nbu-analyzer` `example.nbu`) are exposed as `messages.txt` (UTF-8).
Read-only.

No **binary** `.nbu` sample found on archive.org/GitHub, so binary parsing is
covered by a synthetic fixture (`NyaFsTests/NbuTests.cs`); the text example is
real. `tbvdm/nbu-export` (`nbu.c`) and `jdsn/nbuexplorer` are the format
references.

Nokia `NBF` is a ZIP archive, and `NFB`/`NFC` are text phonebook/message
formats (`NbuExplorer` branches on the extension); they are not NBU containers
and are not parsed here. Nokia firmware for DCT4/BB5 is distributed separately
as `.exe` self-extractors or `.dct`/`.bin` blobs.

## Next steps

1. **Nokia NBU** is implemented (`image.nbu`, binary TOC + VMSG text); one real
   binary `.nbu` would be useful to validate section parsing and add per-file
   extraction for the FileSystem GUIDs.
2. **Motorola SBF** is done: P2K (E398) and Multi-Interface (A855, Z8) share
   `image.sbf`; only raw/compressed Multi-Interface records without a P2K group
   header remain opaque.
3. **Sony Ericsson MBN/FBN**: BABE, K800 semcfs v26, K750 semcfs v23 and K850
   DB3150 are done; remaining SE work is only `xV4`/other exotic containers.
4. **Nokia KaiOS 6300 4G** (`nokia-leo`) uses Qualcomm EDL/GPT + Android
   boot/sparse/ext4, already covered by `disk`/`image.sparse`/`image.boot`; a
   real dump/OTA is needed to validate.

## References

- `jdsn/nbuexplorer` — NBU (and NBF/NFB/NFC) parser (C#).
- `farid1991/patch-se` — Sony Ericsson `.vkp` patches.
- `https://operationse.github.io/` — Sony Ericsson flashing/modding docs.
- `https://firmware.center/firmware/Sony-Ericsson/` — more SE service packages.
- `https://archive.org/details/k750i_r1ca021_red49_vodafone`,
  `https://archive.org/details/droid-1-firmwares`,
  `https://archive.org/details/espoo-u-46.05.40-i-mod-2013-08-13.sbf`.

- `archive.org/details/se-nse-collection-of-sonyericsson-software` (`SE-NSE.rar`)
  — SEFStool4 / main2raw and other 2006-2012 SE tools.
