# MicroDOS (Elektronika BK-0010/0011)

MicroDOS (MDOS 1.0/1.01) is one of the first disk operating systems for the
Soviet Elektronika BK-0010/BK-0011 home computers. Its block format became the
basis of a whole family: NORTON, MKDOS and AO-DOS use the same catalog layout.

- Plugin: `fs.microdos` (aliases `mdos`, `micro-dos`, `bk-microdos`, `mkdos`,
  `norton`), **read-only**.
- Code: `Plugins/NyaFsAncientFs/Microdos{Reader,FilesystemPlugin}.cs`.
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
inspect F:\TEMP\Images\public\ancient\bk-mkdos-chekit.img
load    F:\TEMP\Images\public\ancient\bk-mkdos-chekit.img
ls
ls PROG
ls PROG/RYNOK
export  F:\TEMP\out\bk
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
