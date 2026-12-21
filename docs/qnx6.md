# QNX6 / Power-Safe (`fs.qnx6`, read/write)

QNX6 (qnx6fs, "Power-Safe") is the default filesystem of QNX Neutrino
since 6.4.1. It replaces QNX4's in-place extent chains with dual
superblocks, block-pointer trees and a bitmap.

- Plugin: `fs.qnx6` (aliases `qnx6fs`, `qnx-6`, `power-safe`, `qnx-neutrino`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/Qnx6Reader.cs`, `Qnx6Writer.cs`,
  `Qnx6FilesystemPlugin.cs`.
- Extension: `qnx6` (detection is content-based).
- Block sizes: 512, 1024, 2048, 4096 bytes.
- Reader supports little- and big-endian images, standard 8 KiB bootblock
  layout, no-bootblock layout (superblock at offset 0) and Audi MMI 3G
  superblocks (at offset 0 with MMI field offsets and no long-name
  checksum check).
- Writer always emits the standard layout (8 KiB bootblock + primary
  superblock at `0x2000`, data blocks at `0x3000`, alternate superblock
  area at the end). Little- and big-endian output are selectable.

## Superblocks and layout

- Bootblock: bytes `0..0x1FFF` (8 KiB, zeroed by the writer).
- Primary superblock: at `0x2000`, 512-byte structure inside a 4 KiB
  reserved area.
- Data block 0 starts at `0x3000` (`(superblock_offset + 0x1000)`).
  Block pointers in trees are relative to data block 0.
- Alternate superblock: at `data_start + num_blocks * blocksize`, followed
  by its own 4 KiB reserved area. Total standard image size is
  `16 KiB + num_blocks * blocksize`.
- The active superblock is the valid copy with the higher 64-bit serial
  number; both copies must have valid CRC and matching geometry and
  volume id.
- Standard superblock offsets: magic `0x68191122` @0, CRC32 @4
  (`crc32_be(0, sb[8..512], 504)`), serial u64 @8, ctime/atime @16/20,
  flags @24, version1/version2 @28/30, volume id[16] @32, blocksize @48,
  num_inodes @52, free_inodes @56, num_blocks @60, free_blocks @64,
  allocgroup @68, then four 80-byte root nodes at 72, 152, 232 and 312:
  Inode tree, Bitmap tree, Longfile tree, Unknown.
- MMI superblock offsets: blocksize @40, num_inodes @44, free_inodes @48,
  num_blocks @52, free_blocks @56, spare @60, root nodes at 64, 144,
  224, 304; block 0 starts at `0x1000`; alternate superblock at
  `0x1000 + num_blocks * blocksize`.

Each root node (80 bytes): size u64 @0, 16 u32 block pointers @8..71,
levels u8 @72, mode u8 @73, spare[6] @74. Unused pointers are
`0xFFFFFFFF`. At `levels == 0` the 16 pointers directly address data
blocks. At `levels > 0` each pointer addresses an indirect block of
`blocksize / 4` u32 pointers; up to 5 levels are supported. Logical block
`k` is mapped by extracting `ptrbits = log2(blocksize / 4)` bits per
level, starting with the top-level pointer index `k >> (ptrbits * levels)`.

## Inodes

Each inode is 128 bytes at virtual byte offset `(ino - 1) * 128` in the
inode-table tree (inode numbers start at 1, root is inode 1):

| offset | size | field |
|---|---|---|
| 0 | 8 | size (u64) |
| 8 | 4 | uid |
| 12 | 4 | gid |
| 16 | 4 | creation time (Unix seconds) |
| 20 | 4 | modification time |
| 24 | 4 | access time |
| 28 | 4 | change time |
| 32 | 2 | POSIX mode (`S_IFMT` + permissions) |
| 34 | 2 | extended mode / link count (`ext_mode`) |
| 36 | 64 | 16 block pointers |
| 100 | 1 | block-tree levels |
| 101 | 1 | status (`1` directory, `3` file/symlink, `2` deleted) |
| 102 | 2 | unknown |
| 104 | 24 | reserved |

Reader reports `LinkCount` from `di_ext_mode` and `InodeId` as the inode
number. The writer sets `di_ext_mode` to the directory link count
(`2 + subdirs`) or number of names for hard-linked files.

## Directories and long filenames

A directory is a file of 32-byte records:

- `de_inode` u32 @0, `de_size` u8 @4, short name bytes @5 (at most 27).
- For a long name `de_size = 0xFF`: `de_long_inode` u32 @8 is a logical
  block index inside the Longfile tree and `de_checksum` u32 @12 is the
  QNX long-name checksum of the name bytes:
  `crc = ((crc >> 1) + byte) ^ ((crc & 1) ? 0x80000000 : 0)`.
- A Longfile block starts with `lf_size` u16 @0 followed by up to 510
  name bytes @2.
- `.` and `..` are the first two records and are skipped in the imported
  tree. Names are UTF-8 bytes; empty/`.`, `..`, `/`, NUL and `\` are
  rejected by the writer.
- Symlinks are inodes with `S_IFLNK` mode and the target path stored as
  ordinary data.
- Hard links share one inode among several directory entries; the writer
  supports `HardlinkId` and sets the shared link count.

## Bitmap and holes

The Bitmap tree is a virtual file of `ceil(num_blocks / 8)` bytes, one
LSB-first bit per data block (bit 0 = data block 0, set = allocated).
Padding bits from `num_blocks` to the end of the last bitmap block are
set to 1. The writer fills the bitmap blocks with `0xFF`, clears the free
valid blocks `[used, num_blocks)`, and sets `free_blocks` accordingly.

The reader follows holes (unused `0xFFFFFFFF` pointers inside a declared
size) as zero blocks, matching the Linux driver/qnx6ro handling and
supporting images whose directory `i_size` is rounded up beyond the
allocated leading blocks (for example images generated by `qnx6ro`'s
`gen_qnx6.py`). Invalid block numbers, cycles and truncated indirect
blocks are still rejected. The writer always allocates all blocks of its
files and directories; it produces a fresh filesystem with contiguous
data-block allocation, both superblocks pointing to the same committed
tree (serials 2 and 1), updated checksums and exact free counts.

## Writer options

Options (`set ramfs qnx6.<name> <value>`):

- `qnx6.blocksize` — `512`, `1024` (default), `2048` or `4096`.
- `qnx6.blocks` — data block count when `FsSize` is not set (default
  1024). If `FsSize` is set it must equal `0x4000 + blocks * blocksize`
  and takes precedence.
- `qnx6.inodes` — minimum inode-table entry count (default 64; rounded up
  to a multiple of inodes per block and grown automatically for the tree).
- `qnx6.endian` — `little` (default) or `big`. Big-endian writes all
  on-disk fields in big-endian order (magic `0x68191122`, checksums remain
  the same CRC32-BE algorithm).

## Reader / plugin mapping

- Root uid/gid/permissions via `IRootFsInfo`; inode timestamps to UTC
  `DateTime` (`Created` from `di_ftime`, `Modified` from `di_mtime`).
- Root hidden metadata is not exposed as directory entries (it lives in
  the superblock root nodes); ordinary names such as `.boot` are normal
  files/directories and remain visible. In the real fixtures `.boot` is a
  directory.
- Device/FIFO/socket inodes are skipped and mark `IsComplete = false`;
  symlinks, regular files and directories are fully supported.

## Verification

- Real fixtures:
  - `NyaFsTests/Fixtures/qnx6/qnx6-le.img.gz` — 512 KiB little-endian
    QNX6 image (1024-byte blocks, 496 data blocks, 64 inodes, 467 free
    blocks, 55 free inodes) with `.boot` directory, nested directory,
    symlinks, two long names and `.longfilenames`-style long-name store.
  - `NyaFsTests/Fixtures/qnx6/qnx6-be.img.gz` — same tree in big-endian
    byte order.
- `NyaFsTests/Qnx6Tests.cs` (11 tests): reads both real fixtures and
  imports them through the plugin; writer round-trips nested directories,
  long names (>27 bytes), symlinks, hard links, `.boot` directory, `.altboot`
  file, uid/gid/mode/timestamps; block sizes 512/1024/2048/4096 in little
  endian and 1024 in big endian; a 2050-block file requiring two
  indirection levels with 512-byte blocks; invalid input rejection.
- Independent checks on writer images:
  - `dissect.qnxfs` 1.2 (`QNX6`) reads little- and big-endian and 512-byte
    block images: all names, three-level/large directory paths, symlinks,
    hardlinks (same inode number) and file SHA-256 values match.
  - Independent Python verifier checks both superblock CRCs, byte order,
    geometry, root-node trees, every inode tree pointer, indirect blocks,
    long-name checksums, `.`/`..` links, directory/parent consistency,
    bitmap bits vs. reachable blocks, bitmap padding/tail bytes and free
    block/inode counters on the LE, BE and 2-level-indirect images.
  - `gen_qnx6.py` from `D4ftR0ck/qnx6ro` (independent synthetic QNX6
    generator with 4096-byte blocks, big file with levels=1 and long name)
    is read correctly by our reader.
  - An MMI-layout conversion of our sample image was read correctly by the
    reader (MMI profile, blocksize/geometry/long names/checksum skip).
- Limitations: writer creates a fresh standard-profile image only (no MMI
  output, no in-place CoW snapshot mutation, no reserved per-superblock
  system-area halves, no journal replay); native QNX `mkqnx6fsimg2` /
  `chkfsys` was not available for an oracle run. Reader supports both
  standard and MMI profiles, both byte orders, sparse holes and up to 5
  indirection levels.

References: Linux `Documentation/filesystems/qnx6.rst`, `fs/qnx6`,
`include/linux/qnx6_fs.h`; `sickcodes/qnx-modules`; `D4ftR0ck/qnx6ro`
(`gen_qnx6.py`); `fox-it/dissect.qnxfs` test fixtures.
