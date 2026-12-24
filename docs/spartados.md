# SpartaDOS / BW-DOS (Atari 8-bit) — `.atr`

`NyaFsAncientFs` reads and writes SpartaDOS / BW-DOS filesystems inside Atari
8-bit `.atr` images.

- Plugin: `fs.spartados` (aliases `spartados`, `sparta-dos`, `bwdos`,
  `bw-dos`, `atari-spartados`), **read/write**.
- Files: `Plugins/NyaFsAncientFs/SpartaDosReader.cs`,
  `SpartaDosWriter.cs`, `SpartaDosFilesystemPlugin.cs`.
- Detection requires an ATR header (`96 02`, 128/256/512-byte sectors) and a
  SpartaDOS boot sector (sector 1): filesystem version byte `0x20`
  (SpartaDOS 2/3, BW-DOS), `0x21` (SpartaDOS X) or `0x11`, matching sector
  size code (`0x80`=128, `0x00`=256, `0x01`=512), root directory map, total
  and free sector counts, and a bitmap area that fits inside the image.
  Sector 1 starts at offset 16; 256-byte ATRs may use the standard packed
  first-three-128-byte-boot-sector layout or full 256-byte slots (selected by
  which file length matches the boot's total sector count).
- Boot sector fields used: `rootMap @0x09`, `totalSectors @0x0B`,
  `freeSectors @0x0D`, `bitmapCount @0x0F`, `bitmapFirst @0x10`,
  `volumeName @0x16..0x1D` (8 ATASCII chars), `sectorSizeCode @0x1F`,
  `version @0x20`.
- Free-sector bitmap: `bitmapCount` sequential sectors from `bitmapFirst`;
  sector `n` is free when bit `0x80 >> (n % 8)` in byte `n % (sectorSize*8)/8`
  is set (`1 = free`, `0 = used`).
- Sector maps: sector `0..1` next map, `2..3` previous map, then up to
  `(sectorSize - 4) / 2` little-endian `u16` data sector numbers. Chains are
  followed until the file/directory length is covered; a data sector number
  `0` is an unallocated sparse part and reads as a zero sector. Multi-map
  chains (for example >62 data sectors at 128-byte sectors) are supported;
  map loops, out-of-range sectors, and short chains mark `IsComplete=false`
  and fail `Read` / directory parsing.
- Directories: files of 23-byte entries. Entry 0 is the directory header
  (`status`, parent/own map, 3-byte directory length, name, timestamp);
  subsequent entries with `status & 0x08` (in use) and without `0x10`
  (deleted) are listed until the first `status == 0x00`. Entry layout:
  `status @0`, `map u16 @1`, `size u24 @3`, `name[8] @6`, `ext[3] @14`,
  timestamp `day, month, two-digit year, hour, minute, second @17..22`
  (years 80..99 = 1980..1999, 0..79 = 2000..2079). Nested directories,
  `flags & 0x20` subdirectories, deleted entries skipped, locked files
  (`flags & 0x01`) exposed as mode `0444`, normal files `0644`, directories
  `0755`.
- Names are decoded from ATASCII (printable ASCII, inverse-video bytes
  stripped to `0x00..0x7F`), trimmed, `8.3` joined with `.`, `/` and `\\`
  replaced by `_`; lookup is case-insensitive. Timestamps map to
  `FilesystemEntry.Modified`; invalid dates become `DateTime.MinValue`.
- Reader exposes `VolumeName`, `Version`, `TotalSectors`, `FreeSectors`,
  `BitmapFirst`, `BitmapCount`, `RootMap`, `IsFreeSector(n)`,
  `FileSystemSectorSize`, `IReadCompleteness.IsComplete`,
  `IDirectoryIdentity` (`spartados:<root map>`) and `IRootFsInfo`
  (root `0:0 0755`).

## Writer

`SpartaDosWriter` builds a fresh SpartaDOS ATR image from the universal
filesystem tree (files and directories only; symlinks/devices/fifos/sockets
are rejected). `store out.atr ramfs spartados` works through the plugin.

Options (`set ramfs spartados.<name> <value>`):

- `spartados.sector-size` — `128` (default), `256`, `512`;
- `spartados.sectors` — total sector count (default derived from `FsSize`
  when set, otherwise `720`; range 16..65535);
- `spartados.name` — volume name, 1..8 printable ASCII chars (default
  `SPARTA`, written uppercase padded with spaces);
- `spartados.version` — `20` (SpartaDOS 2/3/BW-DOS, default) or `21`
  (SpartaDOS X); 512-byte sectors force `$21`;
- `spartados.sparse-files` — `auto` (default) keeps source Hole/Unwritten
  ranges, `true` generates holes for all-zero sectors when the input has no
  sparse ranges, `false` writes dense sectors. Unwritten ranges degrade to
  SpartaDOS sparse holes (sector number 0).

Layout: ATR header (magic, paragraph count matching actual image data bytes,
sector size), boot sectors 1-3 (volume table in sector 1; 256-byte ATRs emit
the three boot sectors packed as 128 bytes each, then 256-byte sectors),
free-sector bitmap starting at sector 4
(`bitmapCount = ceil((sectors+1)/(sectorSize*8))`), root directory map +
data, then per directory/file sector maps and data allocated sequentially.
Directories are `23 * (1 + children)` bytes; the root header is `MAIN` with
map `0`, subdirectory headers store the parent map, child entries store the
child's own first map. Sector maps link next/prev and list data sectors up to
`(sectorSize-4)/2` per map; files larger than that span multiple maps. Sparse
sectors are written as `0` in the map without allocating a data sector.
Names are uppercased/sanitized to 8.3 (`A-Z0-9_-$`, other chars `_`), duplicates
(case-insensitive) and names longer than 8.3 are rejected. Missing timestamps
or years outside 1980–2079 are written as zero time bytes. Only files with no
write permission bits (`0444`-style) get the locked flag; directories/files
round-trip permissions and timestamps through the reader.

## ATR sector layout

Sector 1 always starts at offset 16. For 128-byte ATRs every sector occupies
128 bytes. For 256-byte ATRs the reader auto-detects the standard packed
layout (three 128-byte boot sectors, then 256-byte sectors from sector 4;
`16 + 3*128 + (N-3)*256` bytes) and the full-slot layout (`16 + N*256`
bytes). The writer emits the standard packed layout for 256-byte sectors and
uniform slots for 128/512-byte sectors.

## Verification

- `NyaFsTests/SpartaDosTests.cs` — 8 tests:
  - stage 1 read: full tree (HELLO.TXT, SPARSE.BIN sparse sector 0, BIG.BIN
    63 data sectors across two maps, SUB/INNER.BIN locked, deleted OLD.BIN
    skipped, timestamps), plugin `ReadToFs` import, damaged map-loop chain
    fails `Read` and sets `IsComplete=false`, rejection of bad boot/header;
  - writer: round-trip of nested directories, locked/empty files, BIG.BIN
    multi-map, sparse Hole range preserved and re-read; plugin options
    (`name`, `sector-size` 128/256, `version` 0x21, `sparse-files` auto/true/
    false), generated holes from zero sectors and import/store import; 256-byte
    packed ATR length/paragraph header checks and full-slot 256 ATR read;
    invalid types/options and too-small disk rejection.
- Fixtures: `NyaFsTests/Fixtures/spartados/spartados-test.atr.gz` (720
  sectors × 128 bytes, 16-byte ATR header, 1067 gzip bytes), generated by
  `tools/make_spartados_fixture.py`.
- Real image validated manually: SpartaDOS X 4.50 `toolkit.atr` from
  `https://sdx.atari8.info/index.php?show=en_archive` (1,474,192 bytes,
  5760×256-byte sectors, packed boot layout, volume `TOOLKIT`, version `$21`,
  bitmap 3 sectors @4, root map 7, nested directories BAT/BOOT/COMPAT/DLL/
  DRIVERS/SHELLS/UTILS) reads 105 files / 15 directories / 738,781 bytes of
  content with 0 read failures and `IsComplete=true`.

## Limitations

- Writer builds fresh ATR images only; it does not patch an existing
  SpartaDOS disk in place, does not preserve deleted entries or hidden/archive
  flags, and does not generate a bootable DOS loader (boot sector keeps the
  JMP $0680 signature and volume table only).
- 512-byte sectors use uniform slots (non-standard ATR extension); standard
  Atari ATR sizes are 128 and 256 bytes.
- Only regular files and directories are supported; symlinks/devices/fifos/
  sockets are rejected by the writer. No deleted-file recovery and no bitmap
  consistency cross-check against every referenced sector.

Reference: [`atari-disk` Sparta source](https://docs.rs/atari-disk/latest/src/atari_disk/sparta.rs.html),
[`unarc-rs` ATR notes](https://github.com/mkrueger/unarc-rs/blob/main/doc/atr.md),
[SpartaDOS X archive](https://sdx.atari8.info/index.php?show=en_archive).
