# Amstrad CPC AMSDOS / DSK (`fs.amsdos`, read/write)

AMSDOS is the Amstrad CPC disk operating system; its on-disk format is the
CP/M 2.2 directory and allocation layout on 3" 40-track, single-sided,
9 x 512-byte sector disks. CPC disk images are normally stored as CPCEMU
standard (`MV - CPCEMU Disk-File`) or Extended (`EXTENDED CPC DSK File`)
`.dsk` containers.

- Plugin: `fs.amsdos` (aliases `amsdos`, `cpc`, `cpc-amsdos`, `amsdos-dsk`,
  `cpc-dsk`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/CpcDskImage.cs`,
  `AmsdosFormat.cs`, `AmsdosReader.cs`, `AmsdosWriter.cs`,
  `AmsdosFilesystemPlugin.cs`.
- Extensions: `dsk`, `edsk` (detection is content-based).
- Fixtures: `NyaFsTests/Fixtures/amsdos/robot.dsk.gz` (real DATA disk) and
  `cpm22.dsk.gz` (real CP/M 2.2 SYSTEM disk).

## DSK / EDSK container

- 256-byte Disk-Info header: magic, creator string at `0x22` (14 bytes),
  cylinders at `0x30`, sides at `0x31`.
- Standard DSK: uniform track block size (including the 256-byte Track-Info
  header) in little-endian `u16` at `0x32`; no per-track size table.
- Extended DSK: per-track size in 256-byte units at `0x34 + i` for
  `cylinders * sides` entries; zero means the track is not stored.
- Each track block starts with `Track-Info\r\n`; its header carries the
  cylinder (`0x10`), side (`0x11`), sector size code (`0x14`), sector count
  (`0x15`), gap3 (`0x16`) and filler (`0x17`). Sector descriptors at
  `0x18 + i * 8` hold C/H/R/N/ST1/ST2 and the little-endian data length;
  sector payloads start at `0x100` in descriptor order.
- Sectors are located by their **ID (R)**, so track interleaving does not
  affect the filesystem. Both standard (length `128 << N`) and Extended
  (actual length, falling back to `128 << N` when zero) images are read.
  Duplicate sector IDs, truncated tracks and bad Track-Info headers are
  rejected.

## AMSDOS volume formats

CPC AMSDOS uses 40 tracks, 1 side, 9 sectors of 512 bytes and 1 KiB blocks.
The two layouts differ only in sector IDs and the number of reserved tracks:

| Format | Sector IDs | Reserved tracks | Blocks (1 KiB) | Free blocks after directory |
|---|---|---|---|---|
| `data` | `C1..C9` | 0 | 180 | 178 |
| `system` | `41..49` | 2 (boot + CP/M) | 171 | 169 |

Logical sector `s` is sector ID `first_id + s % 9` on track
`reserved + s / 9`. A block is two consecutive logical sectors. The first two
blocks (4 sectors) hold the 64 x 32-byte CP/M directory entries.

Directory entry:

| Offset | Size | Meaning |
|---|---|---|
| `0x00` | 1 | User area 0..15 (`0xE5` = free; all-zero slot also free) |
| `0x01` | 8 | Filename, space padded |
| `0x09` | 3 | Extension, space padded; bit 7 of byte 0 = read-only, bit 7 of byte 1 = hidden/system |
| `0x0C` | 1 | Extent number, low 5 bits (`EX`) |
| `0x0D` | 1 | `S1` (unused) |
| `0x0E` | 1 | Extent number high bits (`S2`, bits 0..5) |
| `0x0F` | 1 | Record count in this extent (0..128, each record 128 bytes) |
| `0x10` | 16 | 1 KiB block numbers for this extent (0 = unused) |

Entries with the same `(user, 8+3 name)` are grouped; extents are numbered
by `EX | S2 << 5`. Each extent covers at most 128 records = 16 KiB. File size
is `last_extent * 16384 + last_record_count * 128`; an entry with `RC = 0`
that still has nonzero block pointers is treated as a full 128-record extent.
The exposed content uses the bytes selected by the used blocks.

## AMSDOS header and reader behavior

A valid 128-byte AMSDOS header at the start of a file is stripped from the
exposed content:

| Offset | Size | Meaning |
|---|---|---|
| `0x00` | 1 | User area in header |
| `0x01` | 11 | 8+3 name |
| `0x12` | 1 | File type (0 = tokenised BASIC, 1 = protected BASIC, 2 = binary) |
| `0x15` | 2 | Load address (LE16) |
| `0x18` | 2 | Length low 16 bits (LE16) |
| `0x1A` | 2 | Execution address (LE16) |
| `0x40` | 3 | Length (LE24) |
| `0x43` | 2 | Checksum (LE16, sum of bytes `0x00..0x42` modulo 65536) |

The header is accepted only when bytes `0x00..0x44` are not all zero, the
checksum matches, and the 24-bit length fits within the file's directory
size minus 128 bytes. Otherwise the file is exposed as raw 128-byte records
(including the record padding).

For valid-header files `Read` returns the exact payload (type 1 protected
BASIC is returned as stored, not XOR-decoded). AMSDOS metadata is reported as
entry xattrs:

- `user.amsdos.type`: header file type as ASCII digits;
- `user.amsdos.load`: load address, `0x` + 4 hex digits;
- `user.amsdos.exec`: execution address, `0x` + 4 hex digits;
- `user.amsdos.hidden`: `1` when the directory system/hidden attribute is set.

Read-only files (bit 7 of extension byte 0) use mode `0444`; other files use
`0644`. User area 0 is exposed at the root, other user areas appear as `uNN`
directories (`u01`, `u02`, ...). There are no subdirectories in AMSDOS itself.
`Format`, `IsDskContainer`, `Container` (parsed `CpcDskImage`), `BlockCount`,
`VolumeBytes` (input size) and `LogicalBytes` (logical volume size) are
available on `AmsdosReader`; `IsComplete` is false when directory entries,
extent chains or block pointers are inconsistent.

Accepted inputs:

- CPCEMU standard or Extended DSK container with 40 cylinders, 1 side and
  9 x 512-byte sectors on every track, IDs `C1..C9` or `41..49` (all tracks
  must be present and uniform for AMSDOS detection);
- raw 184,320-byte CPC DATA disk images (linear logical sectors, no DSK
  header);
- raw 184,320-byte CPC SYSTEM images (2 reserved tracks at the start) and raw
  175,104-byte logical SYSTEM volumes.

Raw inputs are auto-detected only when the catalog is clean and contains at
least one file. Detection of a DSK with matching AMSDOS geometry works for
blank catalogs too. Random data, truncated containers, bad magic, duplicate
sector IDs, wrong sector IDs and non-AMSDOS DSK geometries are rejected.

## Writer

`AmsdosWriter` builds a fresh **Extended DSK** image of 194,816 bytes
(40 tracks x 1 side x 9 sectors x 512 bytes):

- Disk-Info: extended magic, creator `NyaImageTool`, 40 cylinders, 1 side,
  track size 19 x 256 bytes; all tracks 2,560-byte Track-Info + 4,608 bytes
  of sector data.
- Sector descriptor order and gap3 match real CPC disks:
  - DATA: `C1 C6 C2 C7 C3 C8 C4 C9 C5`, gap3 `0x52`;
  - SYSTEM: `41 46 42 47 43 48 44 49 45`, gap3 `0x2A` (reserved tracks 0-1
    are formatted with `0xE5` data, like a blank disk).
- 64 directory entries (2 blocks) initialized to `0xE5`; files allocate
  blocks sequentially from block 2. A file uses one directory entry per
  16 KiB extent (max 64 entries including extents), and blocks fit within
  178 (DATA) or 169 (SYSTEM) free blocks.
- Root files only (no directories, symlinks, devices, FIFO or sockets);
  zero-length files are rejected.
- Names are normalized to uppercase 8.3: split at the last `.`, base max 8
  and extension max 3 characters; characters outside `A-Z 0-9 _ - $` become
  `_`; duplicate normalized names are rejected.
- Without `user.amsdos.type` a file is stored as raw data padded with `0x1A`
  to a 128-byte record boundary (so raw files read back with that padding).
- With a valid `user.amsdos.type` (0..255) a fresh 128-byte AMSDOS header is
  built from the field name, type, `user.amsdos.load`/`exec` (optional,
  default 0, decimal or `0x` hex, 0..65535) and content length; the content
  follows the header. Missing/invalid xattr values cause `CheckFilesystem`
  to fail.
- `user.amsdos.hidden` (`1`/`true`/`yes`) sets the hidden/system attribute;
  read-only is derived from the absence of all write permission bits in the
  item mode (same convention as other ancient filesystem writers).

Option (`set ramfs amsdos.<name> <value>`):

| Option | Default | Meaning |
|---|---|---|
| `amsdos.format` | `data` | New image format: `data` (180 blocks, no reserved tracks) or `system` (CP/M layout, 2 reserved tracks, 171 blocks) |

`FsSize` is ignored: every AMSDOS disk has the fixed 40 x 1 x 9 x 512 geometry.
Editing an existing `.dsk` container in place is not supported; `store` always
writes a fresh Extended DSK image.

Limitations: no Filer-only directory layout beyond the shared CP/M entry
format, no CPC 80-track/2-sided or non-standard CPC formats, no protected
BASIC decoding, no deletion markers/timestamps, no user-area output (only
user 0 is written), no xattrs other than the AMSDOS header/hidden metadata,
and no directory tree.

## Verification

- Fixtures: `robot.dsk.gz` (real DATA disk, 194,816 bytes, 10 files,
  multi-extent text files, BASIC and binary files with AMSDOS headers) and
  `cpm22.dsk.gz` (real SYSTEM disk, 194,816 bytes, 24 files, 2 reserved
  tracks, protected BASIC `DISC.BAS`, header files `RITDEMO.BIN`/`ROINTIME.DEM`,
  raw CP/M `.COM` files). Both are from the MIT-licensed CPC-DISK `test_disks`
  directory.
- Oracle: independent Python implementation
  [CPC-DISK](https://github.com/ChristopheCruz/CPC-DISK) (`cpc_dsk.core.adf` /
  `amsdos` and `python -m cpc_dsk.cli info/list/read`):
  - reading both fixtures matches all 10 + 24 file types, load/exec
    addresses, exact payload lengths and SHA-256 hashes;
  - `store` output rebuilt from both real fixtures is listed/read by CPC-DISK
    with identical file counts, payload lengths and SHA-256 hashes for every
    file (10/10 DATA and 24/24 SYSTEM); the rebuilt SYSTEM image reports the
    same 7 KiB free space and 37 free directory entries as the original;
  - a fresh test image with raw files, a hidden read-only file and
    header-bearing 5,000-byte and 20,000-byte (multi-extent) files is read
    by CPC-DISK with the expected types/load addresses/attributes and
    hashes; adding a file to a written image with `cpc-dsk write` succeeds.
- `NyaFsTests/AmsdosTests.cs` (11 tests) covers real DATA/SYSTEM fixtures,
  DSK/EDSK container parsing, raw logical/disk images, standard DSK,
  attributes/user areas, broken header fallback, invalid images, plugin
  import, Extended DSK writer layout, full SYSTEM rebuild with exact file
  hashes, blank/64-entry/capacity limits, invalid writer inputs and the
  `load`/`store` pipeline.
