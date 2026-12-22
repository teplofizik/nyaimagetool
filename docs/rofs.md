# Symbian OS / EPOC ROFS (`fs.rofs`, read/write)

ROFS is the read-only filesystem used by Symbian OS / EPOC ROM images
(drive `Z:`) and standalone ROM filesystem files.  This plugin implements
ROFS format version `0x200` (magic `ROFS`, Symbian OS 6.x through
Symbian^3 / Nokia S60) for reading and writing, and reads the legacy
`ROFL` entry layout (version below `0x200`).

FFS and LFFS are the raw NOR/NAND flash filesystems used for the writable
Symbian drives (`C:` and later NAND media).  They are not implemented here:
their on-disk formats are not documented in the public Symbian OS sources
and no fixture or host-side oracle was available.  `ROFx` extension images
are also out of scope because their entries can reference a separate core
ROFS image.

- Plugin: `fs.rofs` (format `rofs`, aliases `rofs2`, `symbian-rofs`,
  `symbian`, `symbian-os`, `epoc`, `epoc-rofs`; extension `rofs`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/RofsFormat.cs`, `RofsReader.cs`,
  `RofsWriter.cs`, `RofsFilesystemPlugin.cs`.
- Fixtures (`NyaFsTests/Fixtures/rofs/`):
  - `rofs-build202.rofs.gz` - 3848-byte image produced by the original
    Symbian `ROFSBUILD` 2.02 (Build 596) from a tree with 5 directories
    and 8 files (including an empty file and a 3000-byte file);
  - `rofs-independent.rofs.gz` - 6012-byte independent Python build
    (magic `ROFS`, format `0x200`, 7 nested directories, 27 files,
    UTF-16 names including Cyrillic, empty files, mixed-case names,
    a 3000-byte file);
  - `rofs-independent-legacy.rofs.gz` - 5508-byte independent legacy
    `ROFL` (format `0x100`) build of the same tree.
- Checker/builder: `tools/checkers/rofs/rofs_tool.py`
  (`list`, `check`, `extract`, `gen [--legacy]`).
- Tests: `NyaFsTests/RofsTests.cs` (9 tests).

## Image layout

All integers are little-endian.  The image is a flat container with
32-bit absolute offsets from the start of the ROFS file.

### Header (48 bytes at offset 0)

| Offset | Size | Field |
| --- | --- | --- |
| 0x00 | 4 | magic: ASCII `ROFS` (format `0x200`) or `ROFL` (legacy, format `< 0x200`) |
| 0x04 | 1 | `iHeaderSize` = 0x30 |
| 0x05 | 1 | reserved, 0xFF in ROFSBUILD output |
| 0x06 | 2 | format version `0x0200` (modern) / legacy e.g. `0x0100` |
| 0x08 | 4 | directory tree offset |
| 0x0C | 4 | directory tree size in bytes |
| 0x10 | 4 | file entry table offset |
| 0x14 | 4 | file entry table size in bytes |
| 0x18 | 8 | image timestamp, Symbian `TTime` |
| 0x20 | 1 | image version major |
| 0x21 | 1 | image version minor |
| 0x22 | 2 | image version build |
| 0x24 | 4 | actual image size in bytes |
| 0x28 | 4 | checksum (normally 0; not verified) |
| 0x2C | 4 | maximum image size (`rofssize`) |

The timestamp is a `TTime`: microseconds since midnight on 1 January
year 0.  Leap years before 1600 use the Symbian nominal Julian rule
(every fourth year), which adds 13 leap days over the proleptic Gregorian
calendar; years from 1600 onward use normal Gregorian rules.  ROFS has
one timestamp for the whole image (all entries report it as their
modified time).

In standard images the directory tree starts immediately after the header
(`dirTreeOffset = 0x30`), the file entry table starts at
`dirTreeOffset + dirTreeSize`, and 4-byte aligned file contents start
after the file entry table.

### Directories

A directory block begins with a 12-byte `TRofsDir` header:

| Offset | Size | Field |
| --- | --- | --- |
| 0x00 | 2 | `iStructSize`: size of the header plus physical subdirectory entries, excluding the last entry's trailing alignment padding |
| 0x02 | 1 | padding (0xFF) |
| 0x03 | 1 | `iFirstEntryOffset` = 12 |
| 0x04 | 4 | associated file entry block address, or 0 when the directory has no files |
| 0x08 | 4 | associated file entry block raw size (excludes last entry padding), or 0 |

Subdirectory entries follow immediately (4-byte aligned) and contain the
directory's child directories; their file contents are other `TRofsDir`
blocks addressed by `iFileAddress`.  A directory's files live in the
separate file entry block at `iFileBlockAddress`.

The directory's sort table begins at `dirOffset + iStructSize` (which may
overlap the trailing 0-3 padding bytes of the last subdirectory entry):

- `u16` number of subdirectories, `u16` number of files;
- `u16[subdirCount]` offsets of subdirectory entries, in sorted name
  order, in units of 4 bytes relative to the directory start;
- `u16[fileCount]` offsets of file entries, in sorted name order, in
  units of 4 bytes relative to the file entry block start;
- padded with 0xFF to a 4-byte boundary.

Names are sorted with the Symbian ROFS comparison: ASCII `A`-`Z` fold to
lowercase, other UTF-16 code units compare numerically, and shorter
prefixes sort first.  The physical order of entries is independent of the
sort table; files and subdirectories are kept in separate groups.

### Entries

A modern (`ROFS`, format `0x200`) entry has a 30-byte header followed by
the UTF-16LE name and 0xFF padding to a 4-byte boundary:

| Offset | Size | Field |
| --- | --- | --- |
| 0x00 | 2 | `iStructSize`: aligned total entry size including trailing padding |
| 0x02 | 16 | cached first 16 bytes of file content (0xFF padded); all 0xFF for directory entries |
| 0x12 | 1 | `iNameOffset` = 30 |
| 0x13 | 1 | attributes: `0x10` directory, `0x01` read-only file (other Symbian bits: hidden 0x02, system 0x04) |
| 0x14 | 4 | real file size in bytes; for a subdirectory entry, the child `TRofsDir` `iStructSize` |
| 0x18 | 4 | file content address, or directory block address for a subdirectory |
| 0x1C | 1 | extra attributes (`iAttExtra`; inverted flags, normally 0xFF) |
| 0x1D | 1 | name length in UTF-16 code units (1..255) |
| 0x1E | 2×len | UTF-16LE name |

The 16-byte field after `iStructSize` is the on-disk copy of the first 16
bytes of the file (the E32 UID header for executables); for ordinary data
files ROFSBUILD writes the first 16 content bytes padded with 0xFF.  The
writer reproduces this exactly.

Legacy `ROFL` entries (format below `0x200`) have the same fields but no
16-byte cache: 16-byte header (`u16 iStructSize`, `u8 iNameOffset` = 16,
`u8 iAtt`, `u32 iFileSize`, `u32 iFileAddress`, `u8 iAttExtra`,
`u8 iNameLength`), then UTF-16LE name and padding.

File contents are stored 4-byte aligned, padded with 0xFF.  Empty files
(and files shorter than 16 bytes) have a valid address; empty files
consume no data bytes.  Addresses `0xFFFFFFFF` (and `0` with nonzero
size) mark hidden entries and are skipped by the reader.  Device nodes,
symlinks, FIFOs, sockets and xattrs do not exist in ROFS.

## Reader

`RofsReader(byte[]/ImageData)` validates the header geometry, walks
directories using the sorted offset tables, checks entry bounds and
duplicate/case-folded names, and constructs the tree.  It returns
`Modified` from the image timestamp for every entry, modes `0444` for
read-only files / `0644` otherwise and `0755` / `0555` for directories,
and implements `IReadCompleteness`, `IRootFsInfo` and
`IDirectoryIdentity` (`rofs:<directory offset>`).  Malformed sort offsets,
entry headers, truncated content or invalid addresses set
`IsComplete=false` and skip/clear the affected item; a bad header or
unusable root directory throws `InvalidOperationException`.

Only standalone `ROFS` and legacy `ROFL` images are detected; `ROFx`
extensions are not accepted because they may reference a core image.

## Writer

`RofsWriter` builds a fresh modern `ROFS` (format `0x200`) image in
memory (`RawStream` and inherited `WriteFsTo`):

- options (prefix `rofs`):
  - `rofs.maxsize` - maximum image size (`iMaxImageSize`, default
    `4194304` = 4 MiB; decimal, `0x` hex, optional K/M/G suffix).  The
    generated image must fit; the image is not padded to this size;
  - `rofs.version` - image version `major.minor[.build]` (default
    `0.0.0`);
  - `rofs.time` - image timestamp, ISO-8601 UTC (default empty = current
    time).
- Layout mirrors ROFSBUILD: 48-byte header at 0x30 offset boundary,
  contiguous 4-byte aligned directory blocks in pre-order, contiguous
  file entry blocks in pre-order, then aligned contents.  Every entry
  gets its first 16 bytes cached in the header; sort tables list
  directories and files in Symbian case-folded order; the last
  subdirectory/file entry omits trailing padding where the sort table or
  next block begins.
- Supports files (including empty files, UTF-16 names up to 255 code
  units and contents up to the 2 GiB image limit), directories (depth <=
  64, <= 65535 children and directory block <= 65535 bytes, 16-bit word
  offsets for sort tables) and duplicate content for hardlinked files.
- Rejects xattrs (including root), symlinks, character/block devices,
  FIFOs, sockets, directory hardlinks, empty/invalid names, names over
  255 UTF-16 code units, exact or ASCII-case-folded duplicate names,
  invalid `maxsize`/`version`/`time` options, images exceeding
  `rofs.maxsize` and images above 2 GiB.

## Validation

- Official Symbian `ROFSBUILD` 2.02 (Build 596) produced
  `rofs-build202.rofs.gz`; 2.01 (Build 573) outputs were also checked
  during development.  ROFSBUILD's output established the exact
  directory/file-block boundary details (unpadded last entry, sort table
  placement, 0xFF padding and 16-byte header cache).
- `rofs_tool.py check` reports `RESULT: OK` for the official fixture,
  both independent Python fixtures (modern and legacy), and the C#
  writer's full-tree output (7 directories, 28 files, UTF-16/Cyrillic
  names, 255-character name, empty files, 3000-byte file).
- `RofsTests.cs` covers official and independent fixtures, legacy
  entries, writer round-trip and pipeline inspect/load/store, options,
  rejected inputs and damaged images.  Format details were cross-checked
  against Symbian `rofs.h`/`sr_rofs.cpp`, EKA2L1 `rofs.cpp` and
  NokiaCooker's `Rofs.cs`.
- No Symbian device or ROFS kernel mount/FUSE oracle was available, so
  validation is against the original builder, independent Python parser
  and source-level layout.
