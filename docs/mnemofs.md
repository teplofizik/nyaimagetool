# NuttX MNEMOFS

MNEMOFS is NuttX's NAND flash filesystem (Apache-2.0 / BSD-3-Clause,
Copyright Saurav Pal). It combines log-structured copy-on-write metadata
with per-file CTZ page chains: directory changes append new 64-byte
direntry records that reference the previous live location, old data is
reported deleted and reclaimed, and each directory is one erase block.
The plugin implements format version 1 for reading and writing fresh
volumes.

- Plugin: `fs.mnemofs` (format `mnemofs`, aliases `mnemofs`, `mnemo-fs`,
  `nuttx-mnemofs`, `mnemofs-nand`; extension `mnemofs`), **read/write**.
- Code: `Plugins/NyaFsMcuFs/MnemoFs{Image,Reader,Builder,FilesystemPlugin}.cs`.
- Reference: `apache/nuttx` `fs/mnemofs/{mnemofs.h,mnemofs.c,
  mnemofs_dirent.c,mnemofs_file.c,mnemofs_ctz.c,mnemofs_alloc.c,
  mnemofs_rw.c}` and `include/sys/statfs.h` (`MNEMOFS_SUPER_MAGIC`).
- Checker: `tools/checkers/mnemofs/mnemofs_tool.py` (`check`, `extract`).
- Fixture (`NyaFsTests/Fixtures/mnemofs/mnemofs-sample.bin.gz`): 262144-byte
  raw volume (gzip 2739 bytes) produced by the original NuttX mnemofs VFS
  code on a RAM-backed NAND MTD harness. Geometry: 512-byte pages, 16 pages
  per erase block (8192-byte erase blocks), 32 erase blocks. The final live
  tree has 29 entries (25 files, 4 directories) in 5 directory blocks and 52
  file pages; the root directory was relocated to block 28 (the superblock
  `rootdir` field points there). The build history includes overwritten and
  renamed files, tombstones for `gone.txt` and `tempdir`, directory
  relocation/update chains, a 30-byte name, UTF-8 `привет.txt`, 5000- and
  9000-byte multi-page files, empty file, nested directories and
  `many/f000..f013.txt`.
- Tests: `NyaFsTests/MnemoFsTests.cs` (6 tests).

## Geometry and superblock

All multi-byte fields are little-endian. A volume is `nblocks` erase blocks
of `pagesize * pagesperblock` bytes. NuttX requires a page size large enough
for dirents, `pagesperblock >= 2`, and `npages == nblocks * pagesperblock`;
the raw image length is `npages * pagesize`.

Block 0 page 0 contains the 26-byte superblock (rest of the page is zero):

| Offset | Size | Field | Meaning |
| --- | --- | --- | --- |
| 0x00 | 4 | `magic` | `0x704B8E4D` (`MNEMOFS_SUPER_MAGIC`) |
| 0x04 | 4 | `npages` | Total pages (`nblocks * pagesperblock`) |
| 0x08 | 4 | `pagesize` | NAND page / MTD read-write block size |
| 0x0C | 4 | `pagesperblock` | Pages per erase block |
| 0x10 | 4 | `nblocks` | Total erase blocks |
| 0x14 | 4 | `rootdir` | Current root directory erase block |
| 0x18 | 2 | `version` | Format major version (writer emits 1; >1 rejected) |

The superblock has no CRC. Mount validates geometry and then reads the root
directory block's first page (`mfs_dirmeta_s`, 6 bytes) and checks:
`magic == 197`, `parent == rootdir`, and its checksum. Formatting places the
superblock in block 0 and root directory in block 1; when the root directory
is relocated the new root block gets fresh metadata and the superblock is
rewritten with the new `rootdir` (the fixture's root moved to block 28).

## Directory blocks

Every directory occupies one whole erase block:

- page 0 is the directory metadata record (`magic u8`, `parent u32`,
  `checksum u8`). Root directory metadata uses NuttX `crc8()` (Koopman
  polynomial table 0xB2, `crc8table()` starts with `0xFF` and inverts the
  result). Non-root directories use the folded deterministic 8-bit hash
  because `mnemofs_dirent.c` has its own local checksum helper:
  `mnemofs.c` validates/creates the root metadata with `crc8`, while
  `mfs_dirmeta_write()` creates child directories with folded hash.
- pages `1 .. pagesperblock-1` contain 64-byte direntry records at
  `pagesize / 64` slots per page. Current NuttX appends one record per erased
  page, but scanning checks every slot so legacy packed pages are supported.
  The writer packs entries into page slots to maximise directory capacity.

### Direntry (64 bytes)

| Offset | Size | Field | Meaning |
| --- | --- | --- | --- |
| 0x00 | 1 | `magic` | `131` |
| 0x01 | 2 | `mode` | POSIX type (`S_IFDIR 0x4000`, `S_IFREG 0x8000`) + permission bits |
| 0x03 | 4 | `oldloc` | Previous location for history records; `0` for a head record |
| 0x07 | 4 | `newloc` | Live object location (child dir block or file CTZ head page), or `0` = tombstone |
| 0x0B | 2 | `namehash` | 16-bit mnemofs name hash |
| 0x0D | 30 | `name` | UTF-8 component, zero-padded; max 30 bytes (a 30-byte name fills all 30 with no NUL) |
| 0x2B | 8 | `ctime` | Creation/change time (u64 Unix seconds) |
| 0x33 | 8 | `mtime` | Modification time (u64 Unix seconds) |
| 0x3B | 4 | `size` | File size in bytes; directory records store the erase block size |
| 0x3F | 1 | `checksum` | Folded deterministic hash over the first 63 bytes |

The folded hash (`mfs_deterministic_hash` modulo 256) mixes bytes with
index/reverse-byte terms and distance from the midpoint; the direntry
checksum and non-root dirmeta checksum use it. `namehash` is a 16-bit
weighted byte sum (`((i+1)%65535)+1`, squared, times `(byte+1)`) modulo
65536. Both are implemented identically in the reader, writer, and checker.

### History chains and tombstones

Within one directory block, a head record has `oldloc == 0`. A newer record
for the same object is appended later in the same block with
`oldloc == previous newloc` and an updated `newloc` (file size/head page
change, rename, or directory relocation). Following the chain from a head
record to the last matching successor yields the live entry; a record with
`newloc == 0` is a tombstone and removes the name. If a directory block runs
out of empty pages, NuttX copies the live entries into a new directory
block (write pointers in children and append a relocation record to the
parent, or update the superblock for root) and retires the old block. The
reader follows all chains, ignores stale/tombstoned records, and validates
checksums, names, parent directory metadata, cycles and duplicate live
names. The writer emits fresh head records only.

## File CTZ chains

A regular file is stored as a chain of "CTZ" pages. Logical CTZ unit index
`i` has `dataArea(i) = pagesize - 4*nptrs(i)` payload bytes, where
`nptrs(0) = 0` and for `i > 0`, `nptrs(i) = 1 + v2(i)` (number of trailing
zero bits plus one). Backward pointers are 32-bit little-endian page numbers
at the end of the page: pointer slot `pow` (for `0 <= pow < nptrs(i)`) sits
at `pagesize - (pow+1)*4` and points to the page of unit `i - 2^pow`.
Unit 0 has no pointers and all `pagesize` bytes are payload.

Given the stored file size, the final unit index is derived by walking unit
data areas from offset 0: if the EOF offset is inside a unit, that unit is
the final one; if the file size falls exactly on a unit boundary the
previous unit is final (file size 0 uses unit 0). The direntry `newloc`
(head page) is the page at that final index. To resolve an earlier unit,
follow pointers backwards from the head choosing `pow = min(floor(log2(
index-target)), ctz(index))` at each step, exactly as NuttX
`mfs_ctz_follow()`. File bytes are read sequentially from unit 0 to the
head, truncating to `size`. A fresh empty file allocates one page; the
writer zero-fills unused payload bytes and terminates the page with the
required pointers. Files have no checksums/ECC in the image; the MTD layer
owns NAND ECC.

## Permissions, times and limits

MNEMOFS stores POSIX type + permission bits (root is fixed `0755`), ctime
and mtime; it has no uid/gid, symlinks, device nodes, FIFOs or sockets.
NuttX's current mnemofs code initializes timestamps to zero and does not
update them, but the fields exist on disk; this plugin exposes them as
`Created`/`Modified` (zero -> `DateTime.MinValue`) and the writer implements
`IFilesystemTimeBuilder` to store supplied UTC Unix times.

The plugin caps images at 128 MiB, names at 30 UTF-8 bytes, pages at
64..65536 bytes (power-of-two writer pages), and supports only a good
superblock at block 0 (no bad-block table/OOB parsing). The reader supports
root relocation and subdirectory relocation chains produced by NuttX. The
writer produces a fresh clean volume with no stale generations or deletion
records.

## Writer

`store out.mnemofs ramfs mnemofs` writes a deterministic fresh image:

- validates `page-size`, `pages-per-block`, `blocks` and `FsSize`;
- sorts each directory's children bytewise; assigns root to block 1 and
  each subdirectory the next erase block; rejects a tree that needs more
  directory blocks than the volume has, or more entries than
  `(pagesperblock-1) * (pagesize/64)` slots in one directory block;
- packs head direntries into directory pages `1..`, leaving unused slots
  erased `0xFF`; writes root dirmeta with `crc8` and child dirmeta with
  folded hash;
- allocates file CTZ pages sequentially from the blocks after the directory
  blocks, packing pages from different files into free pages; writes payload
  bytes and backward pointers; rejects content that does not fit;
- writes the 26-byte superblock in block 0 page 0 (rest zero), root in
  block 1 and all unused pages/blocks as erased `0xFF`.

Writer options (`set ramfs mnemofs.<option> <value>`):

| Option | Default | Meaning |
| --- | --- | --- |
| `mnemofs.page-size` | `512` | NAND page size, power of two 64..65536 |
| `mnemofs.pages-per-block` | `16` | Pages per erase block (2..65536; page*ppb <= 16 MiB) |
| `mnemofs.blocks` | `0` | Total erase blocks; 0 = derive from `FsSize` (multiple of erase size) or default 32 when `FsSize` is 0 |

Loaded images preserve `page-size`, `pages-per-block` and `blocks` through
filesystem options; `FsSize` equals the raw image length. Default new volume
is 512*16*32 = 256 KiB.

## Usage

```text
inspect F:\NYAFS\temp\mnemofs\mnemofs-sample.bin
load    F:\NYAFS\temp\mnemofs\mnemofs-sample.bin
ls /
ls /dir1/deep
export  F:\TEMP\out\mnemofs

# Fresh default 512/16 geometry, 32 blocks (256 KiB)
mkfs
file /hello.txt ./hello.txt rw-r--r--
store F:\TEMP\out\mnemofs.bin ramfs mnemofs

# Explicit geometry: 256-byte pages, 8 pages per block, 24 blocks
set ramfs mnemofs.page-size 256
set ramfs mnemofs.pages-per-block 8
set ramfs mnemofs.blocks 24
store F:\TEMP\out\mnemofs-256.bin ramfs mnemofs

# Or derive the erase block count from FsSize (multiple of erase size)
set ramfs size 128K
store F:\TEMP\out\mnemofs-128k.bin ramfs mnemofs

# Independent checker
python tools/checkers/mnemofs/mnemofs_tool.py check F:\TEMP\out\mnemofs.bin
python tools/checkers/mnemofs/mnemofs_tool.py extract F:\TEMP\out\mnemofs.bin F:\TEMP\out\mnemofs-files
```

Validation notes: the original NuttX `mnemofs.c`/`mnemofs_dirent.c`/
`mnemofs_file.c`/`mnemofs_alloc.c`/`mnemofs_ctz.c`/`mnemofs_rw.c` VFS code
(compiled with a small MTD/stub header harness) mounts the fixture and all
C# writer outputs — the 512/16/32 fixture round-trip, a 512/16/16 fresh
image, a 256/8/24 fresh image and a minimal 2-block empty image — resolving
the same paths, sizes, modes and FNV-1a file hashes. The independent Python
checker reports `RESULT: OK` on the same images.
