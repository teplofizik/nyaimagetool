# NORD (Elektronika BK-0010/0011)

NORD is a disk operating system for the Elektronika BK-0010/BK-0011 family.
It uses the MicroDOS block format, but adds its own catalog header fields,
NORD 2.x/3.5 end-of-catalog markers and logical disks.

- Plugin: `fs.nord` (aliases `nord-bk`, `bk-nord`, `nord-os`), **read-only**.
- Code: `Plugins/NyaFsAncientFs/Nord{Reader,FilesystemPlugin}.cs`.
- References: `bkdecmd` (`BKParseImage.cpp`, `imgos/BKFloppyImage_NORD.cpp`),
  <https://github.com/nzeemin/bkdecmd>, and the NORD documentation chapter 23.2
  (`prcoder-1/bk0010-01-docs`).

## Layout

Offsets are octal in the original documentation; decimal/hex equivalents are
shown for clarity.

```text
0x016 (0026)   catalog start sector (0 for a normal disk, or a logical-disk sector)
0x018 (0030)   number of names (NORD 3.5 excludes deleted files)
0x01A (0032)   first free sector
0x01C (0034)   write-protect marker 0123456
0x024 (0044)   catalog copies: 0/1 = one at sector 0, 2 = one at sector 10,
               3 = two copies (sectors 0 and 10)
0x026 (0046)   virtual E: disk fill marker
0x040 (0100)   catalog identification byte (0)
0x100 (0400)   word 0xA72E (0123456) - family signature
0x136 (0466)   disk size in 512-byte blocks
0x140 (0500)   catalog: 24-byte records
```

The catalog is 10 sectors (0-9), the copy is sectors 10-19. The record area
ends at `0x1000` (`012000` octal), so there are 157 records. Files are
contiguous; there is no FAT.

Catalog record (24 bytes):

```text
0   status: 0 normal, 1 protected, 2 bad, 4 read-only,
    0200..0377 deleted; for a subdirectory record this is its number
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

For a logical-disk file (`name[1] == ':'`) the size is `blocks * 512`.

## End of catalog

NORD does not rely on the name count alone. The reader stops at the first
end-of-catalog record:

- status `0` with an empty name (the free-area record);
- status `0377`, parent `0377`, name starting with `-?` (NORD 2.x);
- status `0377` with `len_blk`, `address` and `length` all `0177777`
  (NORD 3.5).

NORD 3.5 stores deleted files outside the name count, NORD 2.x includes them;
scanning to the end marker handles both. The end marker is separate from the
free-area record, and MKDOS may duplicate it.

## Subdirectories and logical disks

A subdirectory is a record whose name starts with `0x7F`; its own number is in
the status byte and its parent number in byte 1. Files point to their parent
number in byte 1. The reader reconstructs the tree from these numbers.

Logical disks are subdirectory-like records whose name contains `.F:` or
`.N:` (e.g. `ДИСК_СТРУК.F:`); their files carry the logical-disk number in
byte 1. They are exposed as ordinary directories, so `ls` and `export` show
the files inside them. The colon is replaced with `_` in the exported path.

Names are KOI8-R. NORD keeps all versions of a same-named file (the latest is
loaded), but the universal filesystem model has one entry per path, so the
first record wins here.

## Usage

```text
inspect F:\TEMP\Images\public\ancient\nord-1.bkd
load    F:\TEMP\Images\public\ancient\nord-1.bkd
ls
ls DRIVERS
ls PASCAL
export  F:\TEMP\out\nord
```

## Samples

- `NyaFsTests/Fixtures/nord/nord-1.bkd` — real NORD 3.5 disk (819,200 bytes):
  21 directories, 123 files, read-only `NORD-10-11v3.5`, logical disks
  `ДИСК_СТРУК.F:` / `ДИСК_БАЗ.N:` with their files.
- `NyaFsTests/Fixtures/nord/nord-bk10-v211.bkd` — real NORD 2.11 disk
  (829,440 bytes): 9 directories, 77 files, `-?` end marker,
  `AUTOEXEC.BAT` 3,042 bytes and `HELP_NORDv2.11` 23,830 bytes.
- Corpus: `public/ancient/nord-1.bkd`,
  `public/ancient/nord-bk10-v211.bkd`.
- Tests: `NyaFsTests/NordTests.cs`.
