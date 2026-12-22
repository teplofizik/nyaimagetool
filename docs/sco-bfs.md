# SCO UnixWare / OpenServer BFS (`fs.sco-bfs`, read/write)

SCO BFS (Boot File System) is the simple flat filesystem used by SCO
UnixWare/OpenServer (and supported read/write by the Linux `fs/bfs`
driver).  It is unrelated to the Be File System (`fs.bfs`, BeOS/Haiku BFS).

- Plugin: `fs.sco-bfs` (format `sco-bfs`, aliases `sco-bfs`, `sco`,
  `sco-unixware-bfs`, `unixware-bfs`, `openserver-bfs`; extension `bfs`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/ScoBfsFormat.cs`, `ScoBfsReader.cs`,
  `ScoBfsWriter.cs`, `ScoBfsFilesystemPlugin.cs`.
- Fixtures (`NyaFsTests/Fixtures/sco-bfs/`):
  - `sco-bfs-mkfs-1m.img.gz` - real empty 1 MiB image from
    `mkfs.bfs -V MYVOL -F MYFS` (48 inodes);
  - `sco-bfs-mkfs-n50.img.gz` - real empty 1 MiB image from
    `mkfs.bfs -N 50` (50 inodes, inode table start is not 512-byte aligned);
  - `sco-bfs-independent.img.gz` - 2 MiB Python-generated populated image
    (96 inodes, 11 directory entries / 10 unique inodes: hardlink pair,
    empty file, 3000-byte file, 600-byte file, 14-byte name, UTF-8 names,
    0444/04755 modes, uid/gid and per-file times).
- Checker/builder: `tools/checkers/sco-bfs/sco_bfs_tool.py`
  (`list`, `check`, `extract`, `gen`).
- Tests: `NyaFsTests/ScoBfsTests.cs` (8 tests).

## On-disk layout

All integers are little-endian; block size is 512 bytes.

### Superblock (block 0, 512 bytes)

| Offset | Size | Field |
| --- | --- | --- |
| 0x00 | 4 | magic `0x1BADFACE` |
| 0x04 | 4 | `s_start`: byte offset of the end of the inode table (`512 + inode_count * 64`) |
| 0x08 | 4 | `s_end`: last byte of the volume (`total_blocks * 512 - 1`) |
| 0x0C | 4 | `s_from` (compaction source block, `0xFFFFFFFF` when clean) |
| 0x10 | 4 | `s_to` (compaction destination block, `0xFFFFFFFF` when clean) |
| 0x14 | 4 | `s_backup_from` (`0xFFFFFFFF` normally) |
| 0x18 | 4 | `s_backup_to` (`0xFFFFFFFF` normally) |
| 0x1C | 6 | filesystem name (`s_fsname`) |
| 0x22 | 6 | volume name (`s_volume`) |
| 0x28 | 472 | padding (zero) |

`mkfs.bfs` formats 6-byte labels as either six spaces (default) or the
string bytes followed by zero padding.  `s_start` is not required to be
512-byte aligned: for an inode count not divisible by 8 (e.g. `-N 50`),
`s_start = 512 + 50*64 = 3712` and the first data block is
`1 + ceil(inode_count / 8) = 8`.  The inode count is always
`(s_start - 512) / 64` (1..512).  `s_from != -1 && s_to != -1` marks an
unclean volume (interrupted compaction); the reader treats it as
incomplete but still readable.

### Inodes

Inodes start at byte 512 (block 1), 64 bytes each, 8 per block.  Inode 2
is the root directory; valid inode numbers are 2..`inode_count + 1`
(including root, so up to 512 inodes total).  `i_mode` contains the Unix
type bits (`0x4000` directory, `0x8000` regular file) plus the 12-bit
permission/special bits (`07777`).

| Offset | Size | Field |
| --- | --- | --- |
| 0x00 | 2 | `i_ino` (matches the slot inode number) |
| 0x02 | 2 | unused/padding |
| 0x04 | 4 | `i_sblock` (first data block; 0 for an empty file) |
| 0x08 | 4 | `i_eblock` (last allocated data block, inclusive; 0 for empty) |
| 0x0C | 4 | `i_eoffset` (last byte offset: `i_sblock*512 + size - 1`; `0xFFFFFFFF` for empty) |
| 0x10 | 4 | `i_vtype` (`1` regular file, `2` directory) |
| 0x14 | 4 | `i_mode` |
| 0x18 | 4 | `i_uid` |
| 0x1C | 4 | `i_gid` |
| 0x20 | 4 | `i_nlink` |
| 0x24 | 4 | `i_atime` (Unix seconds, u32) |
| 0x28 | 4 | `i_mtime` |
| 0x2C | 4 | `i_ctime` |
| 0x30 | 16 | padding |

The root inode has `i_vtype=2`, `i_ino=2`, mode `040755` (masked to
`0755` by the reader), uid/gid from the image (mkfs.bfs uses uid 0,
gid 1), `i_nlink=2`, and a directory size of `(2 + file_entries) * 16`.
Its `i_sblock` is `1 + inode_blocks` and its `i_eblock` reserves
`ceil(inode_count * 16 / 512) = ceil(inode_count / 32)` blocks (the
directory exceeds 1 block only for larger inode counts).

### Directory entries

The filesystem has a single flat root directory (Linux `bfs` cannot
create subdirectories).  Directory data consists of 16-byte entries:
`u16 ino` followed by a 14-byte name padded with zero bytes (a 14-byte
name has no terminating NUL).  Entry `ino=0` is free.  `.` and `..` both
point to inode 2 and come first in mkfs.bfs/Linux directories.  Names
are byte strings; the reader decodes UTF-8 with Latin-1 fallback, the
writer encodes UTF-8 and enforces 1..14 bytes.  Duplicate names are
invalid; names are compared case-sensitively (byte-exact).

### File data and hardlinks

Files occupy contiguous blocks (`i_sblock`..`i_eblock`), with no extents,
indirect blocks or sparse holes.  A nonempty file uses exactly
`ceil(size / 512)` blocks and `i_eoffset = i_sblock*512 + size - 1`.
Blocks are allocated sequentially after the reserved root directory
blocks.  Empty files use `i_sblock=0`, `i_eblock=0`,
`i_eoffset=0xFFFFFFFF`.  Hardlinks are multiple directory entries with
the same inode number; the inode's `i_nlink` counts them.  There are no
symlinks, devices, FIFOs, sockets, xattrs, ACLs or subdirectories.

## Reader

`ScoBfsReader(byte[]/ImageData)` validates the superblock magic and
geometry, inode table size/count, root inode type and block range, the
root directory size (multiple of 16) and all referenced inodes (slot
bounds, matching `i_ino`, file `vtype`, contiguous block range, exact
block count vs size, root-reservation overlap, range within the volume)
and directory entries (bounds, unique names, valid inode references,
hardlink `i_nlink` consistency against the number of entries).  It
exposes root uid/gid/mode via `IRootFsInfo`, directory identity
`sco-bfs:root`, hardlink `InodeId`/`LinkCount` and modified time from
`i_mtime`.  Unclean `s_from/s_to`, directory size not divisible by 16,
bad entries/inodes or `nlink` mismatches set `IsComplete=false` and
skip/clear the affected item; a bad superblock or root inode throws
`InvalidOperationException`.  Only regular files in the root directory
are exposed; non-root directories are unsupported.

## Writer

`ScoBfsWriter` creates a fresh volume in memory (`RawStream` and
inherited `WriteFsTo`), reproducing `mkfs.bfs` layout:

- options (prefix `sco-bfs`):
  - `sco-bfs.blocks` - total 512-byte blocks (default 0 = `FsSize/512`
    if set, otherwise auto-fit with the mkfs minimum of 32 data blocks);
  - `sco-bfs.inodes` - inode count 1..512 (default 0 = mkfs formula
    `8 * (blocks / 800)` clamped to 48..512; in auto mode it is raised
    as needed to hold all files and root entries);
  - `sco-bfs.fsname`, `sco-bfs.volume` - 1..6 bytes (default six
    spaces; shorter strings are zero-padded like mkfs.bfs).
- validates a flat root directory of regular files only: rejects
  subdirectories, symlinks, devices, FIFOs, sockets, xattrs (including
  root), empty/`.`/`..`/slash/NUL names, names over 14 UTF-8 bytes,
  duplicate names, invalid labels/options, volume too small (including
  mkfs's 32-data-block minimum), inode count exhausted and root
  directory capacity (`ceil(inodes/32)*32` entries, including `.`/`..`).
  File hardlinks (`HardlinkId`) share one inode, data and `nlink`;
  the first occurrence supplies data/metadata.  Case-different names
  (`A.TXT` and `a.txt`) are allowed (SCO BFS names are case-sensitive).
- writes superblock, root/file inodes with Unix timestamps (seconds,
  u32), contiguous file blocks in first-occurrence order after the
  root directory reservation, `.`/`..` and file directory entries.

## Validation

- Both real `mkfs.bfs` fixtures pass the Python checker (`RESULT: OK`);
  the C# writer reproduces **both empty images byte-for-byte** (custom
  labels, 48 inodes, and `-N 50` with an unaligned `s_start`), including
  timestamps copied from the fixture.
- The independent 2 MiB Python fixture and the C# writer's full-tree
  output (7 dirs? no: flat 11 entries / 10 inodes with hardlinks,
  UTF-8 names, 14-byte name, empty file, 3000/600-byte files) both pass
  `sco_bfs_tool.py check` (`RESULT: OK`); contents, inode numbers, hardlinks, modes, uid/gid and times
  round-trip through `ScoBfsReader`.
- Format structures were cross-checked against Linux `fs/bfs` (v6.6:
  `super.c`/`inode.c`/`dir.c`/`file.c`, `include/uapi/linux/bfs_fs.h`)
  and util-linux `disk-utils/mkfs.bfs.c`.
- The WSL test kernel has `CONFIG_BFS_FS` disabled, so no kernel mount
  oracle was available; validation relies on the original `mkfs.bfs`,
  Linux source semantics, the independent Python checker and the
  byte-identical empty-image comparison.
- `ScoBfsTests.cs`: 8 tests (real mkfs fixtures, Python fixture, writer
  round-trip, byte-identical mkfs comparison, auto-size/options,
  invalid input/options, damaged images, pipeline inspect/load/store).
