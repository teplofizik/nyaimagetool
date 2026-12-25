# Apple Pascal (UCSD p-System) — read/write

`NyaFsAncientFs` reads and writes original Apple Pascal volumes (the UCSD
p-System filesystem used by Apple Pascal 1.0–1.3 and other Apple II Pascal
environments). It is a flat, contiguous-block filesystem with 512-byte blocks.

- Plugin: `fs.pascal` (aliases `apple-pascal`, `ucsd`, `ucsd-pascal`,
  `p-system`, `pascal-fs`), **read/write**.
- Files: `Plugins/NyaFsAncientFs/PascalFormat.cs`, `PascalReader.cs`,
  `PascalWriter.cs`, `PascalFilesystemPlugin.cs`.
- Extensions: `dsk`, `do`, `po`.

## On-disk layout

- **Blocks and sector order.** One block is 512 bytes. On 5.25" Apple II
  disks a track has 16 sectors of 256 bytes, i.e. 8 blocks. A plain
  `.dsk`/`.do` image is in Apple DOS 3.3 logical sector order, so block `B`
  (track `B/8`, block slot `B%8`) consists of the two 256-byte halves at
  ProDOS sectors `slot*2` and `slot*2+1`, translated through the standard
  DOS interleave table `[0,14,13,12,11,10,9,8,7,6,5,4,3,2,1,15]`. A `.po`
  image is already in ProDOS block order (`block * 512`). The reader checks
  both orders against the directory at block 2 and picks the valid one (on a
  tie the `.po` extension prefers ProDOS order); the other image sizes up to
  65535 blocks work in ProDOS order.
- **Reserved area.** Blocks 0–1 are boot blocks (not interpreted). Blocks 2–5
  hold the fixed 2048-byte directory. File data starts at block 6.
- **Directory.** 26-byte entries packed without block alignment: entry 0 is
  the volume header, followed by `file_count` file entries (maximum 77,
  occupying 2028 bytes of the 2048-byte directory). Entries are sorted by
  starting block; unused tail slots are zero. Files are contiguous runs
  (`start_block` inclusive, `end_block` exclusive), with no allocation bitmap.
- **Volume header** (26 bytes, little-endian):
  - `+0x00` u16: system area start block (always `0`);
  - `+0x02` u16: first block after the directory (always `6`);
  - `+0x04` u16: file type word (always `0` for the volume header);
  - `+0x06` STRING[7]: length byte + up to 7 volume-name bytes (upper-case
    ASCII), padded to 8 bytes;
  - `+0x0E` u16: total blocks in the volume;
  - `+0x10` u16: number of file entries;
  - `+0x12` u16: last access date (zero/unspecified);
  - `+0x14` u16: most recently set date;
  - `+0x16` u32: reserved (zero).
- **File entry** (26 bytes, little-endian):
  - `+0x00` u16: first data block;
  - `+0x02` u16: first block past the end of the file;
  - `+0x04` u16: file type in bits 0–3 (bit 15 is the Filer wildcard flag,
    other bits reserved);
  - `+0x06` STRING[15]: length byte + up to 15 name bytes, padded to 16 bytes;
  - `+0x16` u16: bytes used in the last block (normally `1..512`; `0` is
    treated leniently by the reader as a full last block, see Limitations);
  - `+0x18` u16: modification date.
- **File size** is `(end - start - 1) * 512 + last_bytes` for a non-empty
  run (`0` when `start == end`). File names are 1–15 printable ASCII bytes;
  lookups are case-insensitive. Apple Pascal converts names to upper case.
- **File types.** `0` untyped/volume header, `1` `XdskFile`/`.BAD`, `2`
  `CodeFile`/`.CODE`, `3` `TextFile`/`.TEXT`, `4` `InfoFile`, `5`
  `DataFile`/`.DATA`, `6` `GrafFile`, `7` `FotoFile`, `8` secure directory.
- **Dates.** Packed `YYYYYYY DDDDD MMMM`: month in bits 0–3, day in bits
  4–8, year in bits 9–15. Year fields `0..39` mean 2000–2039, `40..99`
  mean 1940–1999 and `100..127` mean 2000–2027. Month `0` (or an invalid
  month/day) decodes to `DateTime.MinValue`; there is no time-of-day.
- **File content.** `Read` returns the raw file bytes, including for
  `.TEXT` files (the Pascal TEXT 1024-byte header page, CR line endings and
  DLE space compression are application file formats, not filesystem
  metadata). `.CODE`, `.DATA` and other types are raw bytes too.

## Reader

`PascalReader` implements `IFilesystemReader`, `IRootFsInfo` and
`IReadCompleteness`:

- Construction: `new PascalReader(data, sourceName = null)`; static
  `IsPascal(data, sourceName)` and
  `IsPascal(data, sourceName, out bool proDosOrder)`.
- Detection requires at least 6 blocks, an image size that is a multiple of
  512, a valid header (first block 0, next block 6, type word 0, volume name
  1..7 printable ASCII, total blocks 6..65535 and within the image, file count
  at most 77) and positive entry scoring. Each entry is validated for name
  length/printability, block range, last-byte count and non-overlap.
- Properties: `VolumeName`, `TotalBlocks`, `DeclaredFileCount`, `FileCount`,
  `ProDosOrder`, `SectorOrder` (`dos33`/`prodos`), `VolumeModified`,
  `VolumeBytes`, `IsComplete`, `SkippedEntries`.
- Helpers: `GetFileType(path)` (low nibble or `-1`), `GetFileTypeWord(path)`,
  `GetFileStartBlock(path)`, `GetFileEndBlock(path)`,
  `GetFileLastByte(path)`. Root is `0:0 0755`, files are `0:0 0644` with
  their decoded modification date; `FileEntry.Xattrs`/sparse ranges are not
  used.
- Malformed entries (out-of-range blocks, `last > 512`, invalid name length,
  overlaps or duplicate names after sanitising) are skipped and set
  `IsComplete=false` and `SkippedEntries > 0`; the remaining entries are still
  readable. A `0` last-byte count on a non-empty file is accepted as 512.
- The whole directory is read through blocks 2–5; there is no directory
  hierarchy, so `ReadDir` only returns the root files and `Read("/dir/...")`
  returns `null`.

## Writer

`PascalWriter` builds a fresh volume (no in-place editing). The plugin entry
`GetFilesystemWriter` reads the options below and `store out.dsk ramfs pascal`
uses it through the plugin.

- **Supported tree:** flat root only, regular files only, 1..77 files.
  Directories, symlinks, character/block devices, FIFOs and sockets are
  rejected. File names must be 1..15 printable ASCII bytes without `/` or `\`
  (outer whitespace is trimmed), unique case-insensitively; they are written
  upper-case, zero-padded to 16 bytes. Modes, uid, gid and hardlinks are not
  representable and are ignored; files always read back as `0644`.
- **No empty files.** An Apple Pascal file with zero bytes in the last block
  is silently deleted by the operating system at boot, and there is no valid
  empty-run representation, so zero-length files fail `CheckFilesystem` and
  `WriteFs`.
- **Allocation/layout:** files are written sequentially from block 6 in root
  order (so entries are already sorted by start block), contents zero-padded
  to the last block; each destination block occupies its full 512 bytes.
  Blocks 0–1 remain zero, blocks 2–5 contain the volume header and entries
  (remaining directory bytes zero), and unused data blocks stay zero.
- **Dates:** per-file `Modified` is packed when in 1940–2039 (year 2000–2039
  uses fields 0–39); other dates/years become zero. The directory
  “most recently set date” is the newest representable file date and “last
  access” is zero. There is no time-of-day.
- **File type**: `pascal.type` selects `auto` (default), `bad`, `code`,
  `text`, `info`, `data`, `graf`, `foto` or `securdir`. `auto` maps the
  upper-case extension `.BAD`, `.CODE`, `.TEXT`, `.INFO`, `.DATA`, `.GRAF`,
  `.FOTO` to types 1–7 and everything else to type 5 (`data`).
- **Volume sizing:** `pascal.blocks` (6..65535) if set; otherwise `Fs.FsSize`
  when it is a multiple of 512 and in range; otherwise the standard 280
  blocks (140 KiB). A positive `FsSize` that is unaligned or out of range is
  rejected rather than silently replaced.

Options (`set ramfs pascal.<name> <value>`):

| Option | Default | Meaning |
|---|---|---|
| `pascal.volume` | `PASCAL` | Volume name, 1..7 printable ASCII bytes (outer whitespace trimmed), stored upper-case |
| `pascal.blocks` | `280` (or `FsSize`) | Total 512-byte blocks for the fresh volume |
| `pascal.order` | `dos33` | `dos33` writes `.dsk/.do` DOS 3.3 sector order; `prodos` writes `.po` block order |
| `pascal.type` | `auto` | `auto` or an explicit Pascal file type |

`pascal.volume` defaults are also validated by the plugin; explicit values
outside 6..65535 for `blocks`, unknown `order`/`type` values and names longer
than 7 or non-printable fail option application.

Example script:

```text
set ramfs pascal.volume WORK
set ramfs pascal.order dos33
set ramfs pascal.blocks 280
set ramfs pascal.type auto
store "fresh.dsk" ramfs pascal
```

For a ProDOS-ordered image use `set ramfs pascal.order prodos` and a `.po`
output name. `CheckFilesystem` returns false for invalid configuration, too
few blocks, unsupported nodes, duplicate/overlong/bad names, empty files or
insufficient space; `WriteFs` throws `InvalidOperationException`.

## Verification

- `NyaFsTests/PascalTests.cs` — **10/10**:
  - reads the committed real fixture (`PSCAL08`, 23 files, volumes/dates,
    names, types, partial last blocks, SHA-256 content);
  - converts the fixture to ProDOS order in memory and reads it with `.po`
    auto-detection; also verifies DOS order is selected when the extension
    lies;
  - plugin detection and `ReadToFs`;
  - corrupt/truncated/random image detection;
  - writer round-trip with uppercased names, inferred types, partial/full last
    blocks, contiguous allocation and timestamps; explicit invalid program
    dates;
  - ProDOS-ordered writer, raw header offsets, explicit `type=text`, plugin
    option validation;
  - rebuilding the real fixture through the writer (all 23 files preserve
    names, sizes, dates, types, start blocks and contents);
  - rejection of unsupported nodes, empty files, invalid/duplicate names,
    78th file, too-small volumes and invalid writer configuration;
  - corrupt entry handling (`IsComplete=false`, skipped entry);
  - `store ... ramfs pascal` through the script/image pipeline.
- Fixture: `NyaFsTests/Fixtures/pascal/pascal-sample.dsk.gz` (real
  `A2PascalExamples.zip/PASCAL08.DSK`, deterministic gzip; see its README).
- Independent checker: `tools/checkers/apple-pascal/pascal_tool.py` parses
  both sector orders, validates header/directory/block contiguity/names/types
  and prints SHA-256 of every file. It reports `OK` on the committed fixture
  and on the writer's DOS 3.3 and ProDOS outputs (3 files each), matching the
  SHA-256 values asserted by the C# tests.
- Real corpus: all **54** Apple Pascal images (779 files) in the
  `ApplePascalVolumeReader` sample collection (UCSD Pascal 1.0–1.2, Apple
  Pascal 1.1/1.3, Instant Pascal, Apple Fortran, example disks) parse with
  `IsComplete=true` and 0 skipped entries; the scan includes the fixture and
  53 other disks.
- External oracles:
  - `hughbe/ApplePascalVolumeReader` (C# MIT) dumper reads the writer's DOS
    output: volume `HARNESS`, 3 files, types/sizes/start blocks
    and dates `1985-09-03`/`1986-01-02`/`2000-01-02` match; extracted
    `PROG.CODE` and `DATA.BIN.DATA` SHA-256 match the source bytes. (The
    dumper decodes `.TEXT` files itself; NyaFs deliberately returns raw
    bytes.)
  - `a2til.pascal` (Python) reads the writer's ProDOS output and the fixture
    converted to ProDOS order; volume, file types, block runs, sizes and all
    SHA-256 values match.
  - The built `NyaImageTool` CLI auto-detects the plugin from its assembly,
    loads the writer's DOS output and `ls /` lists all three files with the
    expected sizes.

## Limitations

- Fresh images only; no in-place edit, delete/undelete, directory reordering
  or “Krunch” defragmentation of existing volumes. The writer always emits a
  clean fresh volume.
- Flat root only, maximum 77 files, names 1..15 ASCII bytes, no empty files,
  no subdirectories, symlinks, devices, FIFOs, sockets, xattrs, resource
  forks, permissions, ownership or hardlink identity.
- Text decoding (TEXT header pages, CR lines, DLE compression) and CODE
  format parsing are intentionally outside the filesystem reader; raw bytes
  are preserved.
- Reader is lenient for `last_bytes=0` on non-empty files; Apple Pascal
  itself silently removes such entries at boot, which is why the writer
  always writes `512` for a full last block.
- Timestamps are date-only, encoded in 7-bit years; writer keeps 1940–2039
  and zeroes other dates. The volume “most recently set date” is derived from
  file dates because the universal tree does not preserve the volume-header
  field.
- Only 512-byte blocks and the standard 5.25" DOS 3.3 sector mapping are
  handled for DOS-order images; ProDOS-order images can use any block count
  up to 65535. No ProFile Manager partition wrapper or physical-sector
  bitstream decoding (WOZ/SCP) here.

References: [CiderPress Apple Pascal notes](https://ciderpress2.com/formatdoc/Pascal-notes.html),
Apple Pascal 1.3 manual (directory format IV-15, TEXT/CODE formats
IV-16/17), `hughbe/ApplePascalVolumeReader` (MIT), and the Apple II archive
sample collection used for validation.
