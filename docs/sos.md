# Apple SOS (Apple III) — read/write

Apple SOS (Sophisticated Operating System) was the Apple III operating
system; its hierarchical filesystem is the same on-disk format later used by
Apple II ProDOS 8. `NyaFsAncientFs` provides a dedicated SOS plugin that
handles real Apple III volumes, DOS 3.3 sector-ordered `.dsk/.do` images as
well as ProDOS-ordered `.po` images, nested subdirectories, timestamps, sparse
files and seedlings/saplings/trees, and writes fresh volumes.

- Plugin: `fs.sos` (aliases `apple-sos`, `apple3`, `apple-iii`, `sos-fs`),
  **read/write**, Priority 10.
- Files: `Plugins/NyaFsAncientFs/SosFormat.cs`, `SosReader.cs`,
  `SosWriter.cs`, `SosFilesystemPlugin.cs`.
- Extensions: `dsk`, `do`, `po`, `sos`.

The existing `fs.prodos` plugin remains separate for generic ProDOS images
without the SOS volume marker. Real Apple III SOS volumes carry marker `0x75`
in the volume directory header reserved byte; the SOS plugin detects those
(including DOS-ordered `.dsk` files), while marker-less ProDOS images continue
to be handled by `fs.prodos`.

## On-disk layout

All multibyte fields are little-endian; blocks are 512 bytes.

- **Sector order.** `.dsk`/`.do` 5.25" images use Apple DOS 3.3 logical sector
  order; a block uses two 256-byte sectors (`track = block / 8`,
  `slot = block % 8`, ProDOS sectors `slot*2` and `slot*2+1` translated by
  `[0,14,13,12,11,10,9,8,7,6,5,4,3,2,1,15]`). `.po` images use direct ProDOS
  block order (`block * 512`). The reader scores both orders against block 2
  and selects the valid one (`.po` is the tie-breaker); the `.po` path works
  for any block count, the DOS path requires whole tracks (multiple of 4096
  bytes). The writer supports both orders via `sos.order`.
- **Blocks 0-1** are the boot area (block 0 boot loader, block 1 may contain a
  SOS boot loader), not interpreted by the filesystem. **Block 2** is the key
  block of the volume directory. The volume directory is normally 4 blocks
  (2-5), but can be longer or non-contiguous via its block chain. **Bitmap**
  usually starts at block 6; its block count is `ceil(total_blocks / 4096)`.
- **Directory format.** Every directory block starts with two u16 block
  pointers (`prev`, `next`) for bidirectional traversal. Entries are packed in
  slots of `entry_length` bytes (39 in SOS/ProDOS): the first block contains a
  header entry in slot 0, then `entries_per_block - 1` file entries; later
  blocks contain `entries_per_block` file entries starting at offset 4.
  Real SOS 1.0 volumes use `entries_per_block = 12`; SOS 1.2+/1.3 and ProDOS use
  13. Both values are honored from the directory header. Unused entries begin
  with storage type/length byte zero.
- **Volume directory header** (39 bytes at block 2 + 4):
  - `+0x00` byte: `0xF0 | name_length`; `+0x01..0x0F`: volume name (15 bytes,
    zero or arbitrary padding after the length);
  - `+0x10` u16 reserved (`0x0075` on real Apple SOS volumes; zero on ProDOS
    images);
  - `+0x12` u32 modification timestamp (unused by SOS, 0 on real disks);
  - `+0x16` u16 lower-case flags (GS/OS extension; 0 on SOS);
  - `+0x18` u32 creation timestamp;
  - `+0x1C` version, `+0x1D` min_version, `+0x1E` access flags;
  - `+0x1F` entry length (39), `+0x20` entries per block (12 or 13);
  - `+0x21` u16 active file count (not including the header);
  - `+0x23` u16 bitmap start block, `+0x25` u16 total blocks.
- **Subdirectory header** (39 bytes at the first block of a directory file,
  storage type `0x0E`, marked `0x75`/`0x76` at `+0x10`):
  - `+0x10..0x17` reserved (first byte `0x76` on real ProDOS/SOS subdirectories),
    `+0x18` creation timestamp, `+0x1C` version, `+0x1D` min_version,
    `+0x1E` access (redundant, often 0), `+0x1F` entry length, `+0x20` entries
    per block, `+0x21` u16 active file count;
  - `+0x23` u16 parent directory block, `+0x25` parent entry number (1-based
    entry index within that block: header = 1, first file after it = 2, first
    entry in a continuation block = 1), `+0x26` parent entry length (39).
- **File entry** (39 bytes):
  - `+0x00` byte: `storage_type << 4 | name_length`; `+0x01..0x0F` name;
  - `+0x10` file type byte, `+0x11` u16 key block, `+0x13` u16 blocks used,
    `+0x15` u24 EOF (max `0xFFFFFF`);
  - `+0x18` u32 creation timestamp, `+0x1C` version, `+0x1D` min_version,
    `+0x1E` access flags;
  - `+0x1F` u16 aux type, `+0x21` u32 modification timestamp, `+0x25` u16
    header pointer (key block of the owning directory).
- **Storage types.** `1` seedling: key block is the sole data block (always
  allocated, even for a zero-length file); `2` sapling: key block is an index
  block with 256 split low/high u16 data-block pointers; `3` tree: key block is
  a master index with 128 split low/high pointers to index blocks, each with
  256 data-block pointers. For **both** master and normal index blocks the low
  bytes occupy the first half and the high bytes are at offset `+256` (not
  `+128`); this matters for files larger than 128 KiB. A pointer of zero is a
  sparse logical block read as zeroes. `0x0D` is a subdirectory (file type
  `0x0F`), `0x0E` a subdirectory header, `0x0F` the volume header, `0x04`
  Pascal area, `0x05` GS/OS extended file; the reader marks unsupported
  storage as incomplete.
- **Bitmap.** One block holds 4096 bits, MSB-first; bit value **1 = free**,
  **0 = allocated**. The volume bitmap covers `total_blocks` bits; blocks
  0..bitmap_end and all directory/index/data blocks are allocated.
- **Timestamps.** 32 bits: low 16 bits `YYYYYYY MMMM DDDDD` (year in bits 9-15,
  month in bits 5-8, day in bits 0-4), high 16 bits `HHHHHHHH MMMMMM` (hour in
  the high byte, minute in the low byte). Year fields 0-39 mean 2000-2039,
  40-99 mean 1940-1999 and 100-127 mean 2000-2027. Zero or invalid dates decode
  to `DateTime.MinValue`. Seconds are not stored.
- **Access flags.** bit 1 (`0x02`) is write-enable, bit 0 (`0x01`) read-enable,
  plus destroy/rename/backup bits. The reader maps write-enabled files to mode
  `0644`, read-only files to `0444`, directories to `0755`/`0555`. Real SOS
  disks commonly use `0x01`/`0x21`/`0xE3`/`0xC3`.
- **File types.** SOS/ProDOS numeric types: `0x00` typeless, `0x02` Pascal code,
  `0x03` Pascal text, `0x04` text, `0x05` Pascal data, `0x06` binary, `0x07`
  font, `0x08` screen image, `0x09` Business BASIC program, `0x0A` Business
  BASIC data, `0x0B` word processor, `0x0C` SOS system, `0x0F` directory,
  `0x10`/`0x11` RPS data/index, plus user-defined values (e.g. `$5E`/`$5F`).
  The reader exposes the raw byte; the writer maps extensions or an explicit
  option.

## Reader

`SosReader` implements `IFilesystemReader`, `IReadCompleteness`, `IRootFsInfo`
and `IDirectoryIdentity`:

- Construction: `new SosReader(data, sourceName = null)`; accepts valid SOS and
  generic ProDOS-layout volumes. Static `IsSos(data, sourceName)` and
  `IsSos(data, sourceName, out bool proDosOrder)` require the SOS `0x75`
  volume marker and auto-detect DOS/ProDOS order.
- Properties: `VolumeName`, `TotalBlocks`, `EntryLength`, `EntriesPerBlock`,
  `BitmapBlock`, `DeclaredFileCount`, `FileCount` (regular files across the
  tree), `ProDosOrder`, `SectorOrder`, `HasSosSignature`, `VolumeCreated`,
  `VolumeModified`, `VolumeBytes`, `IsComplete`, `SkippedEntries`.
- Helpers: `GetFileType(path)`, `GetAuxType(path)`, `GetAccessFlags(path)`,
  `GetFileStorageType(path)`, `GetDirectoryIdentity(path)` (`sos:<keyblock>`),
  `ReadDir` with `Created`/`Modified`, modes and directory/file types.
- Directory chains are followed with cycle/range checks; header entry counts
  and directory geometry (`entry_length`, `entries_per_block`) come from each
  directory's header and work with both SOS 1.0 (12) and SOS 1.3/ProDOS (13).
  Subdirectories recurse (depth limit 64) with visited-key protection.
  Duplicate names get `~N` suffixes and mark `IsComplete=false`; unsupported
  storage, bad chain pointers, bad keys or count mismatches set
  `IsComplete=false`/`SkippedEntries` while keeping readable entries available.
- File reads handle sparse pointers as zero blocks, sapling index blocks and
  tree master/index blocks (high-byte table at `+256` in both), and cache the
  assembled content per file.

## Writer

`SosWriter` builds a fresh Apple SOS volume from the universal tree.
`store out.dsk ramfs sos` (or `.po`) uses it through the plugin.

- **Supported tree:** regular files and directories, including nested and
  empty directories. Symlinks, character/block devices, FIFOs and sockets are
  rejected. File and directory names are normalized to uppercase and must be
  1..15 characters of `A-Z`, `0-9`, `.` starting with a letter; duplicates are
  rejected case-insensitively. Volume names follow the same rules.
- **File data:** normal files up to `0xFFFFFF` bytes. Storage type follows EOF:
  `<=512` seedling (one block allocated even for zero-length files), `<=131072`
  sapling, larger tree (up to 128 chunks); sparse zero blocks are represented by
  zero pointers (`sos.sparse-files`), with the first block of a file always
  allocated. `Unwritten` and `Hole` ranges both become sparse zero blocks.
- **Directories:** the volume directory is fixed at blocks 2-5 (4 blocks, up to
  `4 * entries_per_block - 1` entries: 51 at 13, 47 at 12). Subdirectories
  allocate as many contiguous blocks as needed for their children; chains use
  prev/next pointers; header names/types/counts/parent pointers/entry numbers
  are written consistently with real SOS/ProDOS layout. Subdirectory headers
  use marker `0x76`, volume header marker `0x75`.
- **Allocation:** metadata blocks 0..5, bitmap blocks starting at 6, then
  subdirectory blocks and file storage sequentially; the bitmap is emitted
  with free bits set (1) and allocated bits clear (0). Boot blocks remain zero.
- **Dates:** creation/modification timestamps preserve hours/minutes from the
  universal tree when in 1940-2039; out-of-range/zero values become 0. The
  volume creation timestamp is the newest representable node time (or current
  time when none exists); the volume modification field and lower-case flags
  are written as 0 like real SOS volumes.
- **File types:** `sos.type` selects `auto` (default), `typeless`, `text`,
  `ptext`, `code`, `pdata`, `binary`, `font`, `screen`, `basic`,
  `basic-data`, `word`, `system`, `rps-data`, or `rps-index`. `auto` maps
  `.TEXT`/`.TXT`/`.DOC` -> `0x04`, `.PCD`/`.CODE` -> `0x02`,
  `.PDA`/`.DATA` -> `0x05`, `.BIN` -> `0x06`,
  `.SYS`/`.KERNEL`/`.DRIVER`/`.INTERP` -> `0x0C`, `.FONT` -> `0x07`,
  `.PIC`/`.PICT`/`.GRAF`/`.FOTO`/`.INV` -> `0x08`, `.BAS` -> `0x09`,
  `.RPS`/`.RPI` -> `0x10`/`0x11`, `.WORD` -> `0x0B`, everything else -> `0x06`.
  Aux type is written as 0 (the universal tree does not preserve aux/type; the
  reader exposes them for inspection).

Options (`set ramfs sos.<name> <value>`):

| Option | Default | Meaning |
|---|---|---|
| `sos.name` | `SOSVOL` | Volume name (1..15, stored uppercase) |
| `sos.blocks` | `280` (or `FsSize`) | Total 512-byte blocks, 8..65535 |
| `sos.order` | `dos33` | `dos33` writes `.dsk/.do` sector order; `prodos` writes `.po` block order |
| `sos.entries-per-block` | `13` | `13` (SOS 1.2+/ProDOS) or `12` (SOS 1.0 layout) |
| `sos.type` | `auto` | `auto` or an explicit SOS/ProDOS file type |
| `sos.sparse-files` | `auto` | `auto` keeps `Hole`/`Unwritten` ranges; `true` generates holes for zero blocks; `false` writes dense data |

Example:

```text
set ramfs sos.name WORK
set ramfs sos.order dos33
set ramfs sos.blocks 280
set ramfs sos.entries-per-block 13
set ramfs sos.type auto
set ramfs sos.sparse-files auto
store "fresh.dsk" ramfs sos
```

For a ProDOS block-ordered `.po` image use `sos.order prodos`. `CheckFilesystem`
returns false for invalid configuration/tree or insufficient space; `WriteFs`
throws `InvalidOperationException`.

## Verification

- `NyaFsTests/SosTests.cs` — **9/9**:
  - real SOS 1.0 fixture (`entries_per_block=12`, 13 files, read-only/writable
    modes, aux `$0054`, zero timestamp, SHA-256 values, dates);
  - real COBOL Demo fixture (nested `COBOL` subdirectory, subdir key block 38,
    `0x76` header marker, parent entry 5, seedling/sapling files, timestamps,
    SHA-256 values);
  - ProDOS-order clone of the real fixture plus marker separation
    (`IsSos` false with marker cleared, `ProDosReader.IsProDos` true);
  - plugin detection, `ReadToFs`, and `load` via the image pipeline;
  - corrupt/random/truncated rejection, bad subdirectory key incomplete
    handling, duplicate-name handling (`~2`, `IsComplete=false`);
  - writer round-trip: nested `SUB` with 16 files + read-only empty subdir,
    empty file, seedling/sapling/tree storage, sparse sapling and sparse tree
    (131073 bytes), modes (`0444`/`0555`), timestamps, auto types, byte-exact
    content and SHA-256 values;
  - writer ProDOS order + `entries-per-block=12` + explicit `type=text` +
    dense mode, raw header fields and plugin option validation;
  - unsupported nodes/names/duplicates/volume/root capacity/too-small volume
    rejection;
  - `store ... ramfs sos` through the script pipeline.
- `NyaFsTests/ProDosTests.cs` — **5/5** including the new
  `ProDos_TreeFileRoundTrip`: drive-by correction of tree master-index high
  bytes at `+256` in `ProDosReader` and `ProDosWriter` (a 131073-byte file now
  round-trips and the master pointers are verified at offsets `+0` and `+257`).
- Fixtures: `NyaFsTests/Fixtures/sos/sos-10-sysutils.dsk.gz` (real Apple 3 SOS
  1.0 System Utilities) and `sos-cobol-demo.dsk.gz` (real Apple 3 COBOL Demo
  Disk 5 with subdirectory), both from apple3.org, deterministic gzip; see
  `Fixtures/sos/README.md`.
- Independent checker: `tools/checkers/apple-sos/sos_tool.py` parses both sector
  orders, validates volume/subdirectory headers, parent pointers/entry numbers,
  directory chains, seedling/sapling/tree and sparse reads, file SHA-256, and
  verifies the bitmap against all allocated metadata/directory/data blocks. It
  reports `OK` on both real fixtures and on the writer's `.po` and `.dsk`
  outputs (including nested subdirs, slight sparse sapling/tree files and
  `entries_per_block=12`).
- External oracle: AppleCommander 1.3.5.13 (Java; ProDOS/SOS support) reads both
  real `.po` fixtures and the writer's ProDOS output and converted DOS-order
  output, lists the root and `SUB` subdirectory (16 files + `EMPTY`), shows
  types/sizes/start blocks/dates/free space (3072 bytes free for the validation
  image), and raw `-g` extraction matches the C# SHA-256 values for
  `HELLO.TEXT`, `READONLY.DATA`, `BIG.BIN`, `SPARSE.BIN`, `SPARSETREE.BIN`,
  `SUB/FILE00.TXT` and `SUB/FILE15.TXT` (including the sparse tree file and
  tree index layout). The CLI image tool auto-detects `fs.sos`.

## Limitations

- Fresh images only; no in-place edit/delete/undelete/rename or subdirectory
  growth of existing volumes.
- No symlinks, device nodes, FIFOs, sockets, hardlink identity, xattr, ACL,
  ownership/security or resource forks. GS/OS extended storage (`0x05`) and
  Pascal-area (`0x04`) files are not decoded; they mark the reader incomplete.
- Writer ignores source file type/aux and permissions except write-enable bit;
  aux is written as 0 and file type comes from `sos.type`/extension. Volume
  timestamps are date/time from universal items, seconds are dropped; file
  system flags/lower-case GS/OS names are not written (names uppercase).
- Sparse files are represented only by zero block pointers (`Hole`/
  `Unwritten` both become sparse); the first block of a file is always
  allocated. Writer dense mode ignores ranges. No `mmap`/streaming for >2 GiB
  (filesystem max is 16 MiB per file, 32 MiB per volume anyway).
- Reader does not validate GS/OS extended fields/lower-case flags or decode
  owner/ACL; bitmap is validated by the external checker but not enforced by
  `SosReader` (writer emits correct free=1 bits). SOS `.dsk` DOS-order path
  requires whole 4096-byte tracks and standard 16-sector interleave; WOZ/SCP
  flux decoding and copy-protected volume-number checks are out of scope.
- Generic ProDOS volumes without the `0x75` SOS marker still use the older
  `fs.prodos` reader/writer; they are not automatically promoted to the SOS
  plugin (the SOS reader can read them if called explicitly).

References: Apple III SOS Reference Manual Volume 1/2 (How SOS Works / The SOS
Calls), [CiderPress ProDOS/SOS notes](https://ciderpress2.com/formatdoc/ProDOS-notes.html),
Apple III archive images at `https://apple3.org/iiisoftware.html`, and
AppleCommander 1.3.5.13 as an external validation oracle.
