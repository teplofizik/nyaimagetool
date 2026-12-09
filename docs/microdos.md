# MicroDOS (Elektronika BK-0010/0011)

MicroDOS (MDOS 1.0/1.01) is one of the first disk operating systems for the
Soviet Elektronika BK-0010/BK-0011 home computers. Its block format became the
basis of a whole family: NORTON, MKDOS and AO-DOS use the same catalog layout.

- Plugin: `fs.microdos` (aliases `mdos`, `micro-dos`, `bk-microdos`, `mkdos`,
  `norton`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/Microdos{Reader,Writer,FilesystemPlugin}.cs`.
- References: `bkdecmd` (`BKParseImage.cpp`, `imgos/BKFloppyImage_MicroDos.cpp`),
  <https://github.com/nzeemin/bkdecmd>, and the BK documentation chapter 21
  (`prcoder-1/bk0010-01-docs`).

## Layout

The catalog lives in the first blocks of the disk (the first side of track 0).
Offsets are octal in the original documentation; decimal/hex equivalents are
shown for clarity.

```text
0x018 (0030)   number of catalog records (0xFFFF = full catalog)
0x01A (0032)   used blocks (MKDOS) / first free sector (NORD)
0x100 (0400)   word 0xA72E (0123456) - MicroDOS catalog signature
0x136 (0466)   disk size in 512-byte blocks
0x140 (0500)   catalog: 24-byte records, up to 157 entries
```

The catalog area ends at `0x1000` (`012000` octal), so there are
`(0x1000 - 0x140) / 24 = 157` record slots. Files are contiguous: a record's
first block and block count point directly at the data. There is no FAT.

Catalog record (24 bytes):

```text
0   status: 0 normal, 1 protected (0444), 2 bad, 0200..0377 deleted;
    for a subdirectory record this is the subdirectory number
1   parent subdirectory number (0 = root)
2   name[14] (a subdirectory name starts with byte 0x7F)
16  first block
18  length in 512-byte blocks
20  BK load address
22  length in bytes modulo 65536
```

The exact file size is:

```text
size = ((blocks * 512) & 0xFFFF0000) + length
```

`length` is the low 16 bits of the size. For files smaller than 64 KiB it is
the exact size; for larger files the high word comes from the block count. The
reader falls back to `blocks * 512` when the stored length is inconsistent.

## Subdirectories

MicroDOS keeps one flat catalog. A subdirectory is a record whose name starts
with byte `0x7F`; its own number is in the status byte and its parent number in
byte 1. Ordinary files point to their parent number in byte 1. The reader
reconstructs the tree from these numbers (with cycle and missing-parent
protection), so nested directories such as `PROG/RYNOK` work.

Names are decoded from KOI8-R, the encoding used by BK software; trailing
spaces are trimmed. Duplicate names are allowed by the format; the first record
wins, because the universal filesystem model cannot hold two files with the
same path.

## Writer

`MicrodosWriter` builds a fresh volume:

- the size comes from the filesystem size when it is a multiple of 512 bytes,
  otherwise from `microdos.blocks` (default `1600`, an 800 KiB disk);
- `set ramfs microdos.label "VOLUME"` — label in the boot area, up to
  20 KOI8-R characters (default `NYAFS`; it must not start with `NORD`, which
  would trigger NORD detection);
- `set ramfs microdos.address 496` — load address recorded for files
  (default `0x01F0`).

The writer fills the catalog header (`0x18` record count, `0x1A` used blocks
including the reserved first 20, `0x100` signature `0xA72E`, `0x136` disk size),
places data contiguously from block 20 (track 0 is reserved for the boot area
and catalog), and stores up to 157 records.  Names are encoded to KOI8-R and
padded to 14 bytes; subdirectories use a `0x7F` prefix, 13 name bytes, a
sequential number in the status byte and the first data block of the directory.
Read-only files get status 1, empty files have zero blocks, and the exact length
is stored in the low 16 bits of byte 22.  Limits: 157 records, 127 directories,
65535 blocks.  No boot code is generated, so the volume is readable but not
bootable.

## Family

The same block layout is used by:

- **MicroDOS** itself (catalog without subdirectories in the early versions);
- **NORTON** (MicroDOS-compatible, flat or with subdirectories);
- **MKDOS** (adds the `051414` marker at `0x102`, fragmented free space and
  MicroCommander; the catalog is still MicroDOS-style).

NORD (`NORD ` at byte 4, or `BY VOLAND` at `0xA0`) and the AO-DOS extended
format (`AO-DOS` label or byte 4 = `032`) are detected but intentionally left
to their own readers. They use the same family signature but different
free-space/backup-catalog rules.

## Usage

```text
inspect F:\NYAFS\Images\public\ancient\bk-mkdos-chekit.img
load    F:\NYAFS\Images\public\ancient\bk-mkdos-chekit.img
ls
ls PROG
ls PROG/RYNOK
export  F:\TEMP\out\bk

build   layout.yaml fresh.img
store   fresh.img ramfs microdos
```

A layout for a fresh 800 KiB volume:

```yaml
schema: 1
format: microdos
size: 800K
options: { label: "NYAFS" }
content: { dir: inputs }
```

## Samples

- `NyaFsTests/Fixtures/microdos/bk-mkdos-chekit.img` — real 800 KiB
  MicroDOS-family (MKDOS) disk from the `3cky/bkemu-android` test resources
  (`test disk.img`): 8 root directories, 86 files, nested `PROG/RYNOK`, KOI8-R
  names such as `ALMIC/ЗАРПЛАТА`.
- `NyaFsTests/Fixtures/microdos/norton-102.bkd` — real NORTON v1.02 disk
  (727,552 bytes): full catalog with `0xFFFF` record count, 62 live records
  (28 duplicate names), protected files and deleted entries.
- Corpus: `public/ancient/bk-mkdos-chekit.img`,
  `public/ancient/bk-norton-102.bkd`.
- Tests: `NyaFsTests/MicrodosTests.cs`.
- The real MKDOS disk rebuilt with `store` keeps the same catalog count (95)
  and used-block count (1146), with all 86 files and 9 directories; the NORTON
  rebuild keeps its 34 visible files.
- Written volumes pass an independent header/catalog/content checker
  (signature, disk size, record/used counts, contiguous starts, sizes, markers,
  KOI8-R names, free areas).
- Extra checks: 157 records (count `0xFFFF`), 158 rejected, 127 directories,
  128 rejected, empty volume, read-only files, a 70 000-byte file and
  KOI8-R names.
