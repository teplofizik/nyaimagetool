# TRS-80 TRSDOS family (external plugin, read/write)

`NyaFsAncientFs` reads the TRS-80 TRSDOS family on DMK images and writes
fresh TRSDOS 1.3, LS-DOS 6, NEWDOS/80, DOSPLUS 3.5 and MultiDOS 1.6/2.10 data
disks:

```text
load "CHURCH DATA.dmk"
ls /
export out/

build layout.yaml fresh.dmk
store fresh.dmk ramfs trsdos
```

## Layouts

| DOS | sectors | granule | entries | directory | HIT |
| --- | --- | --- | --- | --- | --- |
| TRSDOS 2.3/6, LDOS 5, LS-DOS 6 | 0-based, 10 (SD) or 18 (DD) | 5 (SD) or 6 (DD) sectors | 32 bytes, 4 extents + FXDE | cylinder 17 or 20, whole cylinder | DEC-indexed |
| TRSDOS 1.3 | 1-based, 10 (SD) or 18 (DD) | 2 (SD) or 3 (DD) sectors | 48 bytes, 13 extents | cylinder 17, whole cylinder | slot-indexed, system-file table at `0xE0` |
| TRSDOS 2.7DD/2.8 | 1-based, 10 (SD) or 18 (DD) | 2 (SD) or 3 (DD) sectors | 32 bytes, 5 extents + FXDE | cylinder 17, whole cylinder | slot-indexed, system-file table at `0xD0` |
| NEWDOS/80 | 0-based, 10 or 18 per side | 5 sectors | 32 bytes, 4 extents + FXDE | PDRIVE lump, `DDGA` granules | DEC-indexed |

The directory cylinder is read from the boot sector (byte 2 for the 2.3
family, byte 1 for 1.3/2.7) with a fallback to 17/20. Sector 0 of the
directory holds the granule allocation table, sector 1 the hash index table
and the remaining sectors the directory entries. The GAT's unused high bits
identify the layout (set for the 2.3 family, clear for 1.3/2.7), and the HIT
is checked against the one-byte name hash.

The same 2.3-family code also decodes DOSPLUS 3.5/IV and MultiDOS 1.5/2.10,
whose directory and extent layout is TRSDOS 2.3's or LDOS's. NEWDOS/80 gets
its own reader: its PDRIVE table describes `SPT` (both sides), `GPL` granules
per lump and the directory lump, so a lump can span both sides and need not
line up with a track.

Reader features:

- exact sizes: the 2.3 family counts a partly filled last sector in the
  sector count (byte 3 is the EOF offset); 1.3/2.7 keep only full sectors
  there;
- extents can cross lumps/cylinders and continue through FXDE entries (`90`
  attribute, previous locator, `FE`+locator link); 1.3 has 13 extents and no
  continuation entries;
- TRSDOS 1.3 and 2.7 system files `SYS0.SYS`.. come from the HIT sector's
  system-file table (granules for 1.3, sectors for 2.7) and are clipped at the
  next system file's start, as the DOS treats them;
- double-sided images: the DMK header gives the physical sides, and the DOS's
  own flags/PDRIVE give the allocation sides (LS-DOS can use one side of a
  two-sided image);
- read-only files when the protection level is READ or higher;
- flat namespace.

## HDV hard disks

HDV images are read as well (`image.hdv`). The file is a 256-byte header plus
256-byte sectors in cylinder order, head by head. There is no partition table:
the plugin scans every cylinder/head for a boot sector (`00 FE`, byte 2 is the
directory cylinder) and validates the GAT it points to. The media data block
(`03 RSH` at `GAT[0xF5]`, bytes from the drive control table) gives the
partition's cylinder count, head count and granules; without it, the GAT
version (`0x50-0x63` LDOS/LS-DOS, `0x31-0x35` DOSPLUS 3) and `GAT[0xCC]` give
the cylinder count and `GAT[0xCD]` the granule count. Each partition is exposed
as a child named after the GAT label (or `partitionN`), mapped to the linear
volume LDOS sees: one side whose logical cylinders hold `heads × 32` sectors.
That covers cylinder-split and head-split partitions, single or multiple heads,
and partitions that start at a nonzero cylinder or head. A trimmed HDV image
reads missing sectors as zeros. The GAT/HIT/directory layouts are the same as
on floppies, so the same 2.3-family decoder handles them (LDOS 5, LS-DOS 6 and
DOSPLUS 3 hard disk partitions).

NEWDOS/80 hard disks are decoded too. Each partition is one head, from cylinder
0. The PDRIVE table at cylinder 0, head 0, sector 2 describes it: bit 6 of byte
13 and `SPT = 32` mark a hard disk slot, bytes 14-15 are the cylinder count,
byte 3 the sectors per granule, byte 5 `GPL` (granules per lump) and byte 1 the
lump count. The partition's own boot sector (`00 FE`) gives the directory lump.
The directory is 33 sectors (GAT, HIT and 31 entry sectors; HIT byte `0x1F` is
23), the GAT version is `0x82` with one byte per lump, and the rest of the GAT
is `0xFF`. The reader validates the GAT, the HIT hashes and the `DIR/SYS`
extent before accepting the partition.

### HDV writer

`store out.hdv all hdv` rebuilds every edited LDOS/LS-DOS partition in place and
copies the 256-byte header and all other partitions byte-for-byte. A partition
is written with its original geometry from the media data block (heads, granules
per cylinder, sectors per granule, directory cylinder, GAT version) and keeps
its boot sector, label and date. The GAT has one allocation byte per cylinder
(at most 203 cylinders, one partition per file), free granules are `0x00`, the
boot granule and the directory cylinder's granules are allocated, and the media
data block (`03 RSH`) records the partition's start cylinder/head and shape. The
directory holds 34 sectors (GAT, HIT and 32 entry sectors, 256 entries); files
go to free granules, extents never cross a cylinder, FXDEs chain beyond four
extents, and `BOOT.SYS`/`DIR.SYS` are synthesized. NEWDOS/80 hard disk
partitions stay read-only: editing one makes `store` fail instead of silently
dropping the edit.

## Writer

Four layouts are available through the `layout` option:

- `lsdos` (default): a fresh 40-cylinder LS-DOS 6.3 data disk. 18
  double-density sectors, six-sector granules (three per cylinder), GAT/HIT
  and 128 directory entries in cylinder 20, locators in the sparse
  `(entry << 5) | (sector - 2)` space, extents kept inside one cylinder and
  FXDEs for files over four extents; 116 data granules (178 176 bytes).
- `1.3`: a fresh 40-cylinder TRSDOS 1.3 data disk. Sectors numbered 1-18,
  three-sector granules (six per cylinder), GAT/HIT and 80 directory entries
  in cylinder 17, 13 extents per entry, 233 data granules (178 944 bytes).
- `newdos80`: a fresh 40-cylinder, single-sided, 18-sector NEWDOS/80 data
  disk. Five-sector granules, two granules per lump (a lump is ten sectors),
  the PDRIVE table in cylinder 0 sector 2 (`SPT=18`, `GPL=2`, `DDSL=17`,
  `DDGA=4`), the directory at lump 17 (drive sector 170), GAT/HIT plus 18
  entry sectors (144 entries), 72 lumps / 144 data granules, GAT version
  `0x82`, the lockout table mirrored at `0x60`, and the 24-bit NEWDOS/80
  size rule.
- `dosplus`: a fresh 40-cylinder, single-sided, 18-sector DOSPLUS 3.5 data
  disk. Six-sector granules (three per cylinder), GAT/HIT and 128 directory
  entries in cylinder 20, GAT version `0x35`, `0xCD = 0`, the blank password
  hash `E0 42`, free GAT bytes `0xFC` (DOSPLUS reserves the third granule of
  every cylinder) and the lockout table `0xF8`.
- `multidos`: a full MultiDOS 1.5SK/1.6 system disk. It starts from the real 1.5SK
  resident template embedded in the plugin (40 cylinders, single-sided,
  10-sector, five-sector granules, two per cylinder, GAT/HIT and 64 entries in
  cylinder 17), then adds user files without touching `Index`, `ERROR.sys`,
  `CS*.sys` and the other resident entries. The DMK uses the 10-sector
  single-density track length (`0xCC0`).
- `multidos210`: a full MultiDOS 2.10 system disk. It starts from the real
  2.10 resident template (40 cylinders, single-sided, 18-sector, six-sector
  granules, three per cylinder, GAT/HIT and 128 entries in cylinder 17), keeps
  `Command/DOL`, `ERROR/BOL`, `DIR/SYS` and the rest, and adds user files in
  the free slots. GAT version `0xFF`, `0xCC = 5`, `0xCD = 0x42`.

The writers emit a DMK with the IDAM pointer table, `A1` sync bytes and valid
IDAM/data CRCs, write exact sizes and blank passwords, map unreadable
(read-only) modes to protection level READ, regenerate or preserve the system
entries (`BOOT.SYS`/`DIR.SYS` for LS-DOS/DOSPLUS, the real resident for
MultiDOS, none for 1.3), and record only the directory location in the boot
sector. LS-DOS/TRSDOS/NEWDOS/DOSPLUS are data disks; MultiDOS keeps its real
resident and is a full system disk.

Options (set in the layout `options:` or with `set ramfs trsdos.<name>`):

| option | values | default |
| --- | --- | --- |
| `layout` | `lsdos`, `1.3`, `newdos80`, `dosplus`, `multidos`, `multidos210` | `lsdos` |
| `name` | up to 8 letters/digits | `NYAIMAGE` |
| `date` | `MM/DD/YY` | `01/01/80` |

`build` example:

```yaml
schema: 1
format: trsdos
size: 256016
options: { layout: "1.3", name: "MYDISK", date: "12/31/99" }
content: { dir: inputs }
```

Repacking a loaded disk in the 1.3 layout:

```text
load "TRSDOS13.dmk"
set ramfs trsdos.layout 1.3
store fresh.dmk ramfs trsdos
```

Without `set`, `store` uses the LS-DOS 6 layout.

## Limitations

- 10- or 18-sector, 256-byte DMK images; mixed-density boot tracks are
  supported for reading (TRSDOS 2.7DD and NEWDOS/80);
- TRSDOS 2.7SD is not validated (2.7DD and 2.8 are);
- HDV hard disks: LDOS/LS-DOS partitions are rebuilt in place, NEWDOS/80 hard
  disk partitions are read-only; DBLBIT (two physical cylinders per logical one)
  is not supported;
- writers exist for LS-DOS 6, TRSDOS 1.3, NEWDOS/80, DOSPLUS 3.5, MultiDOS
  1.6/2.10 and LDOS/LS-DOS HDV partitions; MultiDOS 4.x is not written;
- the MultiDOS writers start from resident templates embedded from real 1.5SK
  and 2.10 disks, so those disks keep their system files; other DOSes' system
  files are not invented;
- the 1.3 writer emits data disks (no SYS0..SYS14 system files); the reader
  exposes the system files of a real 1.3 disk;
- file dates and passwords are not written.

## Verification

- `trs80-tool` (`lkesteloot/trs80`, MIT) is the reference decoder: the reader
  extracts every file byte-for-byte identically from the TRSDOS 1.3 Model III,
  TRSDOS 2.3 Model I, TRSDOS 2.7DD, LDOS 5.3.1 Model I/III and TRSDOS 6.2.1
  Model 4 templates, including the synthesized `SYS*.SYS` files of the 1.3 and
  2.7 system disks;
- real NEWDOS/80 v2.0/v2.5 (single density, 35/36 files), NEWDOS/80 v2.0
  double-sided (33 files), NEWDOS/80 80-track mixed-density (36 files),
  DOSPLUS 3.5 (38/83 files), DOSPLUS IV (24) and MultiDOS 1.5/2.10 (12/49)
  system disks from David Keil's TRS-80 DOS archive extract byte-for-byte
  identically;
- double-sided LDOS 5.3 and LS-DOS 6.3.1 images (including an LS-DOS image
  that uses only one side of two) extract byte-for-byte identically;
- HDV hard disks: LDOS 5.3 and LS-DOS 6.3 images made by `trs80-tool` (35
  cylinders, one and two heads) extract byte-for-byte identically, including
  a head-split partition that starts on head 1 and a partition whose declared
  `BOOT.SYS` size runs past its granules (clipped the same way as the
  reference) — the partition-to-linear-volume mapping and the files are
  compared byte-for-byte;
- NEWDOS/80 hard disks from the FreHD CD (`FreHDCD.zip`): `M1 Floppy Boot
  images/Newdos80-25/hard4-0` (840 cylinders × 6 heads, 18-sector granules) and
  `M1 Auto Boot images/newdos25` (head 0: 128 cylinders, 5-sector granules;
  heads 1-5: 1024 cylinders, 22-sector granules) — every partition is found,
  the unformatted head 7 slot is skipped, and partitions 1 and 2 extract
  byte-for-byte identically to `trs80-tool`. The committed
  `newdos80.hdv` fixture is the first 12 cylinders of `newdos25` head 0 (with
  the PDRIVE slot and GAT filler adjusted) and passes `trs80-tool check`;
- disks written by the LS-DOS and TRSDOS 1.3 writers pass
  `trs80-tool info/check/dir/extract`; `disk add` can add a file to them,
  which this reader then sees;
- disks written by the NEWDOS/80 writer pass `trs80-tool info/check` with the
  expected PDRIVE (`SPT=18`, `GPL=2`, `DDSL=17`, `DDGA=4`), rebuild the 11 user
  files of a real NEWDOS/80 disk byte-for-byte, and accept a file added by
  `trs80-tool disk add`, which this reader then sees;
- disks written by the DOSPLUS 3.5 writer are identified by `trs80-tool` as
  DOSPLUS 3.5 (`Rules: DOSPLUS 3`), pass `check` (its 39 reserved third
  granules are reported as normal lockout), extract every file byte-for-byte,
  and accept a file added by `disk add`, which this reader then sees. Note that
  `trs80-tool` names a disk after banners in its files, so rebuilding a NEWDOS/80
  system disk in the DOSPLUS layout makes it say NEWDOS/80 — the layout itself
  is DOSPLUS;
- disks written by the MultiDOS 1.x writer are identified by `trs80-tool` as
  MultiDOS 1.5SK (`Rules: MultiDOS 1.x and 2.00`), pass `check`, keep the real
  resident (`Index`, `ERROR.sys`, `CS*.sys`), extract every user file
  byte-for-byte, and accept a file added by `disk add`, which this reader then
  sees;
- disks written by the MultiDOS 2.10 writer are identified by `trs80-tool` as
  MultiDOS 2.10 (`Rules: MultiDOS 2.10`), pass `check` (the boot granule note is
  normal), keep `Command/DOL`, `ERROR/BOL` and `DIR/SYS`, extract every user
  file byte-for-byte, and accept a file added by `disk add`, which this reader
  then sees;
- HDV images rebuilt by this writer pass `trs80-tool info/check/dir` on 35×1,
  80×1, 70×2, 70×4 and 512×4 disks (the last has three partitions starting at
  cylinders 0, 170 and 340, so the media block's 10-bit start cylinder is
  exercised); the header and the untouched partitions stay byte-for-byte
  identical and the edited partition lists and extracts exactly the expected
  files. Loading and storing real 840×6 and 1024×6 NEWDOS/80 disks leaves them
  byte-for-byte identical, and editing a NEWDOS/80 partition is refused;
- MultiDOS 1.x disks have no `BOOT.SYS`/`DIR.SYS` entry; the reader accepts the
  2.3-family layout when the HIT matches every primary entry, so they load
  through the normal pipeline;
- `TrsDosTests` covers the real 1.3, 2.3, 2.7, NEWDOS/80, DOSPLUS and MultiDOS
  disks, double-sided images, all six writers, the 128/80/144/64-entry and
  116/233-granule limits, empty and read-only files, and the pipeline;
- `HdvTests` covers the HDV plugin, single- and multi-head partitions,
  head-split partitions, the linear-volume mapping, the hard disk writer
  (round-trip and geometry limits), the in-place rebuild (only the edited
  partition changes, NEWDOS/80 edits are refused) and the pipeline;
- `Newdos80HdTests` covers the real NEWDOS/80 hard disks, the PDRIVE slots,
  the small fixture and the pipeline.
