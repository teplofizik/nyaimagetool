# AtheOS / Syllable AFS (`fs.afs`, read/write)

AFS (AtheOS File System, later Syllable AFS) is the native journaled
filesystem of AtheOS and Syllable Desktop. It uses 1024-byte blocks in the
reference formatter, allocation bitmaps, B+tree directories, a block journal
and 240-byte inode records stored in whole blocks.

- Plugin: `fs.afs` (aliases `afs`, `atheos-afs`, `syllable-afs`, `atheos`,
  `syllable`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/AfsFormat.cs`, `AfsBTree.cs`,
  `AfsReader.cs`, `AfsWriter.cs`, `AfsFilesystemPlugin.cs`.
- Extensions: `afs` (detection is content-based on the three superblock
  magic values).
- Fixtures: `NyaFsTests/Fixtures/afs/afs-blank.img.gz` (official blank
  formatting layout, 4096 blocks) and `afs-sample.img.gz` (populated sample
  written by `AfsWriter`).

## Superblock and block layout

The superblock is a 1024-byte block at byte offset **1024** (old images may
place it at offset **0**; the reader tries 1024 first and falls back to 0).
It starts with the `AfsSuperBlock_s` structure (172 bytes, little-endian on
x86 Syllable; the reader also accepts a big-endian superblock and image):

| Offset | Size | Field |
|---|---|---|
| `0x00` | 32 | Volume name (NUL-padded bytes) |
| `0x20` | 4 | `as_nMagic1` = `0x41465331` ("AFS1") |
| `0x24` | 4 | `as_nByteOrder` (0 little, 1 big) |
| `0x28` | 4 | Block size (1024, 2048, 4096 or 8192) |
| `0x2C` | 4 | Block shift (`log2(blockSize)`) |
| `0x30` | 8 | Total blocks (`NumBlocks`) |
| `0x38` | 8 | Used blocks (`UsedBlocks`) |
| `0x40` | 4 | Inode size (must equal block size) |
| `0x44` | 4 | `as_nMagic2` = `0xdd121031` |
| `0x48` | 4 | Blocks per allocation group (`blockSize * 8`) |
| `0x4C` | 4 | Allocation-group shift (`log2(blockPerGroup * blockSize)`) |
| `0x50` | 4 | Allocation group count |
| `0x54` | 4 | Flags |
| `0x58` | 8 | Log block run (group, start, len) |
| `0x60` | 8 | Log start block (`as_nLogStart`) |
| `0x68` | 4 | Valid log blocks (pending journal) |
| `0x6C` | 4 | Log size in blocks (must match the log run length) |
| `0x70` | 4 | `as_nMagic3` = `0x15b6830e` |
| `0x74` | 8 | Root directory inode run |
| `0x7C` | 8 | Deleted-files directory inode run |
| `0x84` | 8 | Index directory inode run |
| `0x8C` | 4 | Boot-loader size in blocks |
| `0x90` | 28 | Padding |

Validation mirrors `afs_validate_superblock`: block shift/size consistency,
inode size equal to block size, `UsedBlocks <= NumBlocks`, group geometry,
allocation-group coverage, log run length/size, and valid log block count.

Reference layout (1024-byte blocks, 32 boot-loader blocks, 2048-block log):

- byte `0..1023`: boot block (zero for data images);
- byte `1024..2047`: superblock;
- boot-loader area (32 blocks) followed by allocation bitmap blocks;
- bitmap start = `ceil((bootLoaderSize * blockSize + 1024 + 1024) / blockSize)`
  = **34** for the reference geometry; one bitmap block covers an allocation
  group (`blockSize * 8` blocks). **Bit set = used**, bit 0 of byte 0 is block
  0; bits beyond `NumBlocks` are set;
- 2048 log blocks follow the bitmap blocks (`LogStart = BitmapStart + groupCount`);
- below 65540 blocks (64 MiB at 1024-byte blocks), root/index/deleted inode
  blocks are allocated sequentially after the log (2083, 2084, 2085 with one
  bitmap block and log start 35); at or above the threshold they live in
  allocation group 8 at blocks 0, 1, 2 (`8 * 8192 + 0/1/2`).

## Inode and data stream

An inode is stored in a whole `blockSize` block. The on-disk structure is the
240-byte `AfsInode_s` (i386 layout):

| Offset | Size | Field |
|---|---|---|
| `0x00` | 4 | `ai_nMagic1` = `0x64358428` |
| `0x04` | 8 | `ai_sInodeNum` run (group, start, len = 1) |
| `0x0C` | 4 | UID (`int32`) |
| `0x10` | 4 | GID (`int32`) |
| `0x14` | 4 | Mode: POSIX type bits (`S_IFREG` `0100000`, `S_IFDIR` `0040000`, `S_IFLNK` `0120000`, `S_IFIFO` `0010000`, `S_IFCHR` `0020000`, `S_IFBLK` `0060000`, `S_IFSOCK` `0140000`) plus 12 permission bits |
| `0x18` | 4 | Flags (`INF_USED=1`, `INF_ATTRIBUTES=2`, `INF_LOGGED=4`) |
| `0x1C` | 4 | Link count (kernel validates 0 or 1) |
| `0x20` | 8 | Creation time, microseconds since Unix epoch |
| `0x28` | 8 | Modification time, microseconds since Unix epoch |
| `0x30` | 8 | Parent inode run (empty for root) |
| `0x38` | 8 | Attribute-directory inode run (empty if no big attributes) |
| `0x40` | 4 | Index type / attribute type (`e_KeyType*`: 0 NONE, 1 INT32, 2 INT64, 3 FLOAT, 4 DOUBLE, 5 STRING) |
| `0x44` | 4 | Inode size (equal to block size) |
| `0x48` | 4 | In-memory VNode pointer (zero on disk) |
| `0x4C` | 144 | `DataStream_s` (see below) |
| `0xDC` | 16 | Padding |
| `0xEC` | 4 | `ai_SmallData[1]` placeholder (entries start after the 240-byte inode at offset `0xF0`) |

`BlockRun_s` is 8 bytes: `int32 group`, `uint16 start`, `uint16 len`; the
absolute block number is `group * BlockPerGroup + start` (with
`BlockPerGroup = blockSize * 8`).

`DataStream_s` (144 bytes at inode offset 76):

- `direct[12]` runs, then `MaxDirectRange` (int64) = total blocks in direct
  range;
- `Indirect` run (pointer blocks; each block contains `blockSize / 8`
  `BlockRun_s` entries), then `MaxIndirectRange` = cumulative blocks covered
  through the indirect range;
- `DoubleIndirect` run, then `MaxDoubleIndirectRange` = cumulative blocks
  covered through the double-indirect range;
- `Size` (int64) = logical file size in bytes.

Data is addressed block-wise in order: direct runs first, then runs listed
in indirect pointer blocks, then double-indirect (
`[ID block][ID ptr] -> [direct pointer block][ptr] -> data run`). The kernel
allocates double-indirect data runs in groups of `BLOCKS_PER_DI_RUN = 4`
blocks and pointer blocks in runs of 4; the reader follows that layout
(`nOff = pos % 4`, direct-pointer block, first-level pointer, etc.). The
writer emits contiguous direct runs only (split across allocation-group
boundaries as needed, up to 12 runs per stream).

## Directory B+tree

A directory's data stream contains a B+tree, starting at offset 0 with the
32-byte `BTree_s` header:

- `bt_nMagic` = `0x65768995` at +0;
- `bt_nRoot` int64 at +4 (byte offset of root node inside stream);
- `bt_nTreeDepth` int32 at +12 (1 = root is a leaf);
- `bt_nLastNode` int64 at +16 (stream size, node area starts at 1024);
- `bt_nFirstFree` int64 at +24 (`-1` when none).

Nodes are 1024 bytes:

- header: `bn_nLeft` (+0), `bn_nRight` (+8), `bn_nOverflow` (+16) int64,
  `bn_nKeyCount` (+24) int32, `bn_nTotKeySize` (+28) int32;
- keys are packed at +32; key index array starts at aligned
  `(32 + totKeySize + 3) & ~3` and stores cumulative `int16` end offsets;
- values are int64 entries immediately after the key-index array;
- leaves have their values = absolute inode block numbers and are linked by
  `bn_nLeft`/`bn_nRight` (`-1` at ends); `bn_nOverflow = -1`;
- internal nodes store `keys[i] = first key of child i+1`, `values[i] =
  offset of child i`, `bn_nOverflow = offset of last child`; depth > 1 is
  read by following `values[0]` from the root to the leftmost leaf and then
  walking leaf `bn_nRight` links (keys are bytewise sorted, shorter key first
  on equal prefix).

An empty directory has `DataStream.Size = 0` and no tree. The writer packs
keys into 1024-byte leaves and builds balanced internal levels (verified with
a 3300-entry directory resulting in a 3-level tree).

## Extended attributes

Attribute entries in the SmallData area at inode offset 240 are sequential:

```
u32 type; u16 nameSize; u16 dataSize; name[nameSize]; data[dataSize]
```

and terminate at the first entry with `nameSize == 0`. If an inode has an
attribute directory (`ai_sAttribDir`), that directory is a normal B+tree
directory mapping attribute names to attribute inode block numbers; each
attribute inode is a regular file whose data stream is the attribute value
and whose `ai_nIndexType` is the attribute type (`e_KeyType*`).

`AfsReader` exposes attributes as `FilesystemEntry.Xattrs` (and root
attributes through `GetRootXattrs`) using the raw attribute name as key and
the raw value bytes. Attribute type is not represented in the NyaFs xattr map;
`AfsWriter` chooses the type from the value (valid UTF-8 without NUL →
STRING, 4 bytes → INT32, 8 bytes → INT64, otherwise NONE). Xattrs whose
serialized entries fit in `blockSize - 240` bytes (784 bytes at 1024-byte
blocks) are written as SmallData; otherwise all attributes of that inode go
to an attribute directory with regular-file attribute inodes.

## Symlinks, FIFO and devices

- Symlinks (`S_IFLNK`) store the target path as their data stream (inline-like
  direct data blocks; short targets are small direct streams).
- FIFO (`S_IFIFO`) has an empty data stream.
- The Syllable AFS implementation only permits regular files, directories,
  symlinks and FIFO nodes (`afs_mknod` rejects character/block devices and
  sockets). The reader maps character/block/socket mode bits if present (no
  device numbers are stored, so `ReadDevice` reports 0:0); the writer rejects
  them.

## Journal

The superblock records `validLogBlocks` pending journal blocks starting at
`LogStart` (circular within the log run). The journal is a sequence of
`blockSize`-byte index blocks followed by up to 128 data blocks; each int64
index entry is the destination block number (0 terminates the index list).
`AfsReader` replays pending blocks into an in-memory copy of the image before
reading; the input buffer is not modified, `JournalReplayed` reports whether
replay happened. Clean images written by `AfsWriter` have `validLogBlocks = 0`
and a zeroed reserved log area. The reader accepts little- and big-endian
images (all integer fields swapped as a unit); the writer emits little-endian.

## Reader API

`AfsReader` exposes `VolumeName`, `BlockSizeBytes`, `TotalBlocks`, `UsedBlocks`,
`FreeBlocks`, `BitmapUsedBlocks`, `VolumeBytes`, `BigEndianOrder`,
`SuperBlockOffset`, `BitmapStart`, `JournalReplayed`, `IsComplete`; it
implements `IFilesystemReader`, `IReadCompleteness`, `IRootFsInfo`,
`IRootXattrs` and `IDirectoryIdentity` (`afs:<inode-block>`). Files are read
on demand (not materialized during tree construction); directory B+tree
blocks and SmallData/attribute-directory xattrs are read while building the
tree. Any malformed inode/B-tree/stream marks `IsComplete = false` while
keeping readable entries. Paths are exposed with relative components (`/dir`
entries have paths like `dir/file`); timestamps come from microseconds since
the Unix epoch.

Limitations: no journal writeback, no ACLs/security labels, no hardlink
identity (AFS validates link counts 0/1), no device numbers, no index-file
operations beyond reading attribute directories, no repair of inconsistent
bitmaps (`BitmapUsedBlocks` is reported separately for comparison).

## Writer

`AfsWriter` builds a fresh, clean AFS volume with 1024-byte blocks, a
zeroed boot block, superblock at byte 1024, 32-block boot-loader area,
allocation bitmap block(s), 2048-block zero log, and special root/index/
deleted inodes (sequential below 65540 blocks, group 8 blocks 0..2 above it).
The tree is packed into directory B+trees (multi-level when needed), files
are stored as direct runs (each stream may span up to 12 allocation groups),
and all inodes/bitmaps/superblock are written consistently. Used block count
is computed from the actual allocation bitmap and matches `NumBlocks -
FreeBlocks`.

Options (`set ramfs afs.<name> <value>`):

| Option | Default | Meaning |
|---|---|---|
| `afs.name` | `NYAAFS` | Volume label, up to 31 UTF-8 bytes |
| `afs.blocks` | `4096` | Volume size in 1024-byte blocks when `FsSize` is unset (minimum 3000; auto-doubles when the tree needs more, maximum 98304 blocks = 96 MiB for direct-run output) |

`FsSize`, when set, takes precedence and must be a multiple of 1024 bytes
between 3000 and 98304 blocks; a too-small size fails `CheckFilesystem`.
Supported nodes: regular files (including empty files), directories,
symlinks and FIFO. Rejected: character/block devices, sockets, empty/`.`/`..`
names, names longer than 255 UTF-8 bytes, duplicate names in one directory
(names are case-sensitive), invalid xattr names (empty, NUL, >255 bytes),
UID/GID > 2^31-1, options out of range, invalid `FsSize`, trees deeper than
64 directory levels, and streams requiring more than 12 allocation-group
runs. Xattr values may be large (stored in attribute files when needed).
There is no sparse/unwritten support, no hardlink identity, no journaled
output and no editing of existing volumes.

## Verification

- Fixture `afs-blank.img.gz`: 4096-block blank volume
  generated with a standalone port of the reference `afs_initialize` routine
  from [SyllableOS/Syllable](https://github.com/SyllableOS/Syllable)
  (`system/sys/kernel/fs/afs/afs.c`, GPL-2.0-or-later), 1024-byte blocks,
  creator layout exactly matching the source (`super=172`, `inode=240`,
  bitmap at block 34, log at 35, root/index/deleted at 2083/2084/2085,
  used = 2086). Reader verifies superblock, bitmap count, root mode and
  completeness.
- Fixture `afs-sample.img.gz` (4 MiB, gzip 6.7 KiB): populated volume written
  by `AfsWriter` with regular/empty/large files, nested directories, empty
  directory, short and 300-byte symlinks, FIFO, UTF-8 name, SmallData xattrs,
  big-attribute directory and root xattr. Pinned SHA-256 of contents in
  `AfsTests`. Extracted byte-for-byte (all files, symlink targets, sizes)
  with an independent userspace reader `afsextract` built from GRUB Legacy
  `system/sys/boot/grub/stage2/fsys_afs.c` and `afs.h` (same Syllable repo).
- GRUB-based `afsextract` also validated a writer image containing a
  3300-file directory (3-level B+tree): all 3300 names listed and extracted;
  and a 64 MiB-volume image with group-8 special inodes.
- `NyaFsTests/AfsTests.cs` (13 tests): official blank fixture, populated
  sample fixture, writer full-tree round-trip (directories, symlinks, FIFO,
  UTF-8 names, timestamps, UID/GID/mode, small and big xattrs/root xattr),
  journal replay, synthetic indirect and double-indirect stream layouts,
  3300-entry deep B+tree, explicit empty/minimum-size volume, multi-group
  direct-run split, 65540-block group-8 special-inode volume, invalid
  inputs, legacy offset-0 superblock, big-endian superblock/inode/bitmap
  image and pipeline `load`/`store`.
- No public installed AFS disk image was found in the accessible archives
  (Syllable live CDs ship an ISO9660 installer payload, not an AFS volume);
  the fixtures are therefore an official-format blank volume plus
  oracle-validated writer output rather than a third-party populated disk.

References: [SyllableOS/Syllable](https://github.com/SyllableOS/Syllable)
(`system/sys/kernel/fs/afs/{afs.c,afs.h,afs_inode.c,attribs.c,balloc.c,btree.c,btree.h,journal.c,stream.c}`),
GRUB Legacy `fsys_afs.c`/`afs.h` in the same repository, and AtheOS/Syllable
AFS documentation in the source comments.
