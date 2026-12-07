# Apple II DOS 3.3 (`fs.dos33`, read-only)

DOS 3.3 is the disk operating system of the Apple II. A `.dsk`/`.do` image is a
raw 5.25" disk: 256-byte sectors, 16 per track, usually 35 tracks (140 KiB) or
40 tracks (160 KiB).

- Plugin: `fs.dos33` (aliases `dos-3.3`, `a2dos`, `apple2-dos`, `dos33`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/Dos33Reader.cs`, `Dos33Writer.cs`,
  `Dos33FilesystemPlugin.cs`.
- Extensions: `dsk`, `do`, `po` (detection is content-based).

## Layout

```text
track 17 / sector 0   VTOC
track 17 / 15..1      catalog (7 entries per sector)
data sectors          one track/sector list (TS list) per file, then data
```

- VTOC: first catalog track/sector at `0x01`/`0x02`, volume at `0x06`,
  max TS pairs at `0x27`, tracks at `0x34`, sectors per track at `0x35`,
  bytes per sector (LE, 256) at `0x36`.
- Catalog sector: next catalog track/sector at bytes 1/2; entries at `0x0B`,
  35 bytes each: first data track, first TS-list sector, type+flags, 30-byte
  name (high-ASCII: bit 7 set on every character, padded with `0xA0`), sector
  count (LE).
- Type byte: `0x80` = locked, low bits `0x00` text, `0x01` integer, `0x02`
  Applesoft, `0x04` binary, `0x08` SYS, `0x10` relocatable. `0xFF` first track
  marks a deleted entry.
- TS list: next TS-list track/sector at bytes 0/1; `(track, sector)` pairs from
  `0x0C`, 122 per sector. A `(0, 0)` pair is a sparse block and reads as zeroes.

## Sector order

DOS 3.3 metadata addresses sectors in DOS logical order. Plain `.dsk`/`.do`
images store sectors in that order directly. Images decoded from WOZ/SCP flux
(and `.po` files) store the same physical sectors in ProDOS logical order, so
the reader translates every metadata sector through the standard
DOS-to-ProDOS interleave (`0,14,13,12,11,10,9,8,7,6,5,4,3,2,1,15`). The reader
tries both orders and picks the one whose catalog chain parses; the extension is
only a tie-breaker. The table matches AppleWin's `ms_SectorNumber[]` DOS/ProDOS
tables and a `.po` produced this way is recognized by the built-in ProDOS
reader.

## File contents

- Text (`T`): trailing NUL padding is trimmed, so the result is the usual text.
- Binary (`B`): the DOS 4-byte header (2-byte load address, 2-byte length) is
  kept and the content is trimmed to `4 + length`.
- Other types (`A`/`I`/`S`/`R`): full allocated sectors, because DOS stores only
  a sector count.
- Locked files get mode `0444`, others `0644`.

## Writer

`Dos33Writer` builds a fresh image from a flat NyaFS root:

- `set ramfs dos33.type T|I|A|B|S|R` — DOS type for all written files
  (default `B`; note that the universal tree does not keep the original type);
- `set ramfs dos33.volume 1..254` — VTOC volume number (default 254);
- `set ramfs dos33.tracks 35|40` — image size, unless the loaded image already
  has a 35/40-track size;
- VTOC at 17/0, catalog at 17/15..1 (105 entries), allocation from the end of
  the disk, TS lists chained every 122 data sectors;
- track 0 and track 17 are reserved; locked files (no write bits) get the
  `0x80` catalog flag;
- zero-length files are rejected (DOS 3.3 has no representation for them).

## Limitations

- the writer emits a fresh flat image; it does not preserve original file types
  (the universal tree has no DOS type) and does not support zero-length files;
- 5.25" 16-sector disks only (13-sector DOS 3.2 is not supported);
- flat namespace (DOS 3.3 has no subdirectories);
- deleted entries are skipped; stale/garbage catalog slots are ignored;
- file names with high-bit graphics characters are mapped to `_` (bit 7 is
  stripped, so non-ASCII graphics collapse); duplicate names get a `~2`, `~3`
  suffix;
- all-zero names (possible on real disks) become `FILE_<track><sector>`.

## Verification

- fixture `NyaFsTests/Fixtures/dos33/dos33-test.dsk`, generated with
  [dos33fsprogs](https://github.com/deater/dos33fsprogs) (`mkdos33fs` + `dos33`):
  locked text `HELLO`, binary `DATA` (load `$2000`, 1000 bytes) and `BASIC`;
- fixture read back both as a DOS-order `.dsk` and as a ProDOS-ordered image;
- all 122 `.dsk` images shipped with dos33fsprogs were parsed and their catalog
  entries/locked flags cross-checked against `dos33 CATALOG`;
- the real DOS 3.3 System Master disk (`011a_DOS_3.3_System_Master` from
  archive.org, 19 files) is parsed correctly, including its locked BASIC/binary
  files (`public/ancient/dos33-system-master.dsk`);
- `Dos33Tests` covers detection, listing, content, modes, sector order and the
  plugin/pipeline path.

References: *Beneath Apple DOS* (VTOC/catalog/TS list layout),
<https://github.com/deater/dos33fsprogs>, AppleWin
`source/DiskImageHelper.cpp` (sector interleave tables).
