# NuttX XIPFS (Execute-In-Place File System)

XIPFS is NuttX's read/write filesystem for memory-mapped NOR/NAND flash.
Every file is stored as a single physically contiguous run of whole erase
blocks so that `mmap()` can return a direct pointer into the flash and a
module can execute in place. Files are immutable after close; deleting a file
leaves a hole that the on-target defragmenter can later coalesce. All
metadata is committed as CRC-protected generations in a small ring, giving
power-fail atomicity without a journal.

The plugin implements on-disk version 2 for reading and writing fresh images.
Reference: `apache/nuttx` `fs/xipfs/{xipfs.h,xipfs_flash.c,xipfs_meta.c,
xipfs_vfs.c,xipfs_mmap.c,xipfs_alloc.c,xipfs_defrag.c}` and
`include/nuttx/fs/xipfs.h` (Apache-2.0).

- Plugin: `fs.xipfs` (format `xipfs`, aliases `xipfs`, `nuttx-xipfs`,
  `xip-nand`, `nuttx-xip`; extension `xipfs`), **read/write**.
- Code: `Plugins/NyaFsMcuFs/Xipfs{Image,Reader,Builder,FilesystemPlugin}.cs`.
- Checker: `tools/checkers/xipfs/xipfs_tool.py` (`check`, `extract`).
- Fixture (`NyaFsTests/Fixtures/xipfs/xipfs-sample.bin.gz`): 262144-byte raw
  volume (gzip-compressed to 2661 bytes) produced by the original NuttX
  `xipfs_flash.c` + `xipfs_meta.c` + `lib_crc32.c` through a RAM-backed MTD
  harness. Geometry: 512-byte read/write blocks, 4096-byte erase blocks, 64
  erase blocks (58 data blocks). The final tree has 44 entries (40 files and
  4 directories) and reached generation 49 in ring slot 0; all four ring slots
  hold older valid generations from the build history, including a deleted
  `gone.txt` and a removed `tempdir`. Files include empty `empty.bin`,
  `hello.txt`, `trail.bin` with trailing zeros, 100-byte `config.bin`,
  5000-byte `big.bin` (2 erase blocks), 9000-byte `huge.bin` (3 blocks), a
  31-byte name, UTF-8 `привет.txt`, nested `dir1/nested.txt`,
  `dir1/deep/leaf.bin`, `empty_dir` and `many/f000..f029.txt`.
- Tests: `NyaFsTests/XipfsTests.cs` (7 tests).

## Geometry and layout

All integers are little-endian. A volume consists of `nblocks` whole erase
blocks of `erasesize` bytes; each erase block is programmed in MTD read/write
blocks of `blocksize` bytes. NuttX requires `erasesize > blocksize`,
`erasesize % blocksize == 0`, a metadata slot of at least two read/write
blocks and a volume of at least seven erase blocks.

Standard layout written by the plugin (and by NuttX format):

| Erase blocks | Contents |
| --- | --- |
| 0 | superblock copy A |
| 1 | superblock copy B |
| 2..5 | metadata ring, 4 slots (one metadata generation per erase block) |
| 6..`nblocks-1` | data region, contiguous whole-erase-block file extents |

The superblock stores `meta_start`, `meta_nblocks`, `data_start` and
`data_nblocks`, so the reader honors the layout recorded in a valid
superblock instead of assuming the standard values.

### CRC32

XIPFS uses NuttX `crc32`/`crc32part`: reflected polynomial `0xEDB88320`, an
explicit initial value (0 for all XIPFS CRCs) and **no final XOR**. This is
not the same as `zlib.crc32` (which starts with `0xFFFFFFFF` and inverts the
result). The known vector `"123456789"` hashes to `0x2DFD2D88`.

### Superblock (40 bytes, at offset 0 of blocks 0 and 1)

| Offset | Size | Field | Meaning |
| --- | --- | --- | --- |
| 0x00 | 4 | `magic` | `0x58495046` (`"XIPF"`) |
| 0x04 | 4 | `version` | `2` |
| 0x08 | 4 | `erasesize` | Erase block size in bytes |
| 0x0C | 4 | `blocksize` | MTD read/write block size in bytes |
| 0x10 | 4 | `nblocks` | Total erase blocks (`nblocks * erasesize == image size`) |
| 0x14 | 4 | `meta_start` | First erase block of the metadata ring (2) |
| 0x18 | 4 | `meta_nblocks` | Ring length in erase blocks (4, at least 2) |
| 0x1C | 4 | `data_start` | First erase block of the data region (6) |
| 0x20 | 4 | `data_nblocks` | Number of erase blocks in the data region |
| 0x24 | 4 | `crc` | NuttX CRC32 over bytes 0..35 |

The remaining bytes of the first read/write block stay erased (`0xFF`).
Copy B is at byte offset `erasesize`. The reader uses copy A when valid and
falls back to copy B (at `erasesize` or at a power-of-two erase boundary when
copy A is erased/corrupt). Geometry is rejected unless
`blocksize >= 64` and divisible by 64, `erasesize > blocksize`, erase is a
multiple of block size, the image length matches `nblocks * erasesize`, and
the layout fits inside `nblocks` (with `meta_nblocks >= 2`,
`meta_start + meta_nblocks <= data_start`, `data_start + data_nblocks <= nblocks`).

### Metadata ring and generations

Each ring slot is one erase block. Its first read/write block starts with a
16-byte generation header:

| Offset | Size | Field | Meaning |
| --- | --- | --- | --- |
| 0x00 | 4 | `magic` | `0x5847454E` (`"XGEN"`) |
| 0x04 | 4 | `seq` | Monotonic generation sequence number |
| 0x08 | 4 | `nentries` | Number of 64-byte dirents in this generation |
| 0x0C | 4 | `crc` | NuttX CRC32 over the 12 header bytes above + body blocks |

The body starts in the next read/write block and holds `ceil(nentries /
(blocksize / 64))` full read/write blocks. The maximum number of entries in
one generation is `(erasesize/blocksize - 1) * (blocksize/64)` (for example
56 entries for 512/4096). The CRC is computed over the little-endian 12 bytes
`magic`, `seq`, `nentries` with init 0, then continued over every full body
block used (unused dirents and tail bytes are `0xFF`, included in the CRC).
Header padding bytes after byte 16 are not hashed.

Commit erases the next slot, writes the body blocks, and finally programs the
header block; the header write is the single commit point. On mount all ring
slots are verified and the valid slot with the highest `seq` wins; a corrupt
or torn newer slot automatically falls back to the previous valid generation.
An empty generation is valid (`nentries = 0`, no body blocks, CRC over the
12 header bytes only).

### Directory entries (64 bytes)

| Offset | Size | Field | Meaning |
| --- | --- | --- | --- |
| 0x00 | 32 | `name[32]` | NUL-terminated UTF-8 component, max 31 bytes |
| 0x20 | 4 | `size` | File size in bytes (`0` for directories) |
| 0x24 | 4 | `start_block` | Absolute erase block of the contiguous extent (0 for dirs) |
| 0x28 | 4 | `nblocks` | Extent length in erase blocks (`0` for dirs) |
| 0x2C | 4 | `flags` | Bit 0 (`0x1`) marks a directory |
| 0x30 | 2 | `id` | Unique non-zero 16-bit identity (root is implicit id 0) |
| 0x32 | 2 | `parent` | Parent directory id (`0` = root) |
| 0x34 | 12 | `reserved` | Zero on write, ignored on read |

The root directory has no dirent; it is always id 0. Directories carry no
extent (`size`, `start_block`, `nblocks` are zero). Regular files must have
`start_block >= data_start`, `nblocks > 0`, an extent inside the data region
and `size <= nblocks * erasesize`. The reader also validates unique ids,
unique names per parent, parent existence/type, cycle-free parent chains and
non-overlapping extents. Empty files are stored with `size = 0` but typically
`nblocks = 1` (the allocator's `blocksneeded(0) == 1`).

### File data

A file's bytes are stored at `start_block * erasesize` and span consecutive
erase blocks for `size` bytes. Data bytes within the last programmed page are
followed by `0xFF` padding; every unused byte of the extent and the rest of
the data region stay erased (`0xFF`). Files are write-once/immutable on
NuttX; XIPFS has no holes, sparse regions or multi-extent files.

## Metadata and limitations

XIPFS stores only names, tree topology, sizes and extents. NuttX reports
uid/gid 0 and mode `0555` for both files and directories (root included), with
no timestamps, symlinks, devices, FIFOs or sockets. The plugin reflects that:
all entries are read with mode `0555` and the writer masks nothing because it
always emits the same read-only mode. NuttX XIPFS has no rename operation,
only create/dir/remove; the plugin exposes the generic tree builder and
writes a fresh volume.

The plugin caps images at 128 MiB, names at 31 UTF-8 bytes, and the tree at
one generation's capacity and available contiguous data blocks. It does not
implement on-target defragmentation, bad-block management or XIP `mmap()`; it
parses the on-disk state. The reader accepts a damaged/erased superblock copy
A via copy B, and falls back to the newest valid metadata generation; invalid
dirents are dropped while `Complete` becomes `false`.

## Writer

`store out.xipfs ramfs xipfs` writes a fresh deterministic volume:

- validates geometry from the options and/or `FsSize`;
- assigns directory/file ids depth-first in bytewise-sorted name order
  (root id 0, entries 1..N);
- allocates each file one contiguous run of whole erase blocks sequentially
  from `data_start` (empty files get one block); rejects content that does not
  fit;
- writes both superblock copies, a stale empty generation `seq = 1` in ring
  slot 0 and the current generation `seq = 2` in slot 1, with 64-byte dirents
  and full write-block CRC;
- writes file bytes at each extent start, leaving all other bytes `0xFF`;
- rejects symlinks, devices, FIFOs, sockets, duplicate/conflicting paths,
  invalid names, and overflow of the generation entry limit.

Writer options (`set ramfs xipfs.<option> <value>`):

| Option | Default | Meaning |
| --- | --- | --- |
| `xipfs.block-size` | `512` | MTD read/write block size; power of two 64..65536 |
| `xipfs.erase-size` | `4096` | Erase block size; multiple of block size, greater than it, max 16 MiB |
| `xipfs.blocks` | `0` | Total erase blocks; 0 = derive from `FsSize` (must be a multiple of erase size) or default 64 when `FsSize` is 0 |

A loaded image preserves `block-size`, `erase-size` and `blocks` through
filesystem options, and `FsSize` equals the raw image length. Output is
deterministic for a given tree and geometry, but is not byte-identical to an
arbitrary NuttX-generated fixture because ids, on-disk entry order and ring
history depend on the original operation sequence.

## Usage

```text
inspect F:\NYAFS\temp\xipfs\xipfs-sample.bin
load    F:\NYAFS\temp\xipfs\xipfs-sample.bin
ls /
ls /dir1/deep
export  F:\TEMP\out\xipfs

# Fresh default 512/4096 volume, 64 erase blocks (256 KiB)
mkfs
file /hello.txt ./hello.txt rw-r--r--
store F:\TEMP\out\xipfs.bin ramfs xipfs

# Explicit 256-byte pages, 4096-byte erase blocks, 16 erase blocks
set ramfs xipfs.block-size 256
set ramfs xipfs.erase-size 4096
set ramfs xipfs.blocks 16
store F:\TEMP\out\xipfs-256.bin ramfs xipfs

# Or drive the size from FsSize (must be a multiple of erase-size)
set ramfs size 1M
store F:\TEMP\out\xipfs-1m.bin ramfs xipfs

# Independent checker
python tools/checkers/xipfs/xipfs_tool.py check F:\TEMP\out\xipfs.bin
python tools/checkers/xipfs/xipfs_tool.py extract F:\TEMP\out\xipfs.bin F:\TEMP\out\xipfs-files
```

Validation notes: the original NuttX `xipfs_meta_mount()` (compiled with
RAM-MTD stubs) mounts the fixture and the C# writer outputs (including the
512/4096 fixture round-trip and a 256/4096 fresh image), resolving all entries
and hashing file contents identically. The independent Python checker reports
`RESULT: OK` on the same images.
