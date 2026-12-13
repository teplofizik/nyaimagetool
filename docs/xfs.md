# XFS

XFS v5 volumes are read and written (`fs.xfs`, alias `xfs`). The writer builds
a fresh "first clean snapshot"; it does not edit an existing filesystem.

## Reading

The reader supports v4 and v5, both byte orders, 4 KiB blocks, extents and
btree data forks, shortform/block/leaf/node directories, symlinks (including
v5 remote `XSLM` blocks), device nodes (v5 `(major << 18) | minor` encoding),
and shortform extended attributes. Hardlinks are exposed as separate entries.

## Writing

The writer emits a **v5 (CRC) filesystem** with this fixed feature set:

```
crc=1, finobt=0, rmapbt=0, reflink=0, inobtcount=0, bigtime=0,
sparse=0, nrext64=0
```

Geometry: 4096-byte blocks, 512-byte sectors, 512-byte inodes, exactly **two
allocation groups**, `agblocks >= 4096` (16 MiB), an internal **4 MiB log**
(1024 blocks) at AG1 block 4, and 4-block AGFLs. The image size is taken from
`Fs.FsSize` (`fs-size`) or grows from 32 MiB with the content.

Layout follows mkfs:

- block 0 of each AG holds the superblock, AGF, AGI and AGFL (sectors 0-3);
- AG0 roots: bnobt block 1, cntbt block 2, inobt block 3; AGFL 4-7; the first
  64-inode chunk at block 8 (`rootino 64`, `rbmino 65`, `rsumino 66`);
- AG1: same headers/btrees, log at block 4, AGFL after the log, free space
  after that;
- all free-space btrees and the inode btree are single-leaf trees; additional
  inode chunks are taken from AG0's free extent, and all AGF/AGI/sb counters
  (`fdblocks`, `icount`, `ifree`, `longest`, ...) are kept exact;
- every metadata buffer gets a CRC32C (superblock, AG headers, btree blocks,
  inodes, directory blocks, remote-symlink blocks), and the log gets mkfs's
  initial clean-unmount record. A fully zeroed log can make the kernel choose
  the "totally zeroed log" recovery path and hang on unmount after a large
  checkpoint, so the record is written explicitly.

Supported entries:

- **files**: hardlinks share one inode and directory entries (`di_nlink`);
  inline extent lists while they fit the data fork, otherwise a
  level-1 `BMA3` bmbt leaf (up to ~5020 extents); files may span both AGs,
  empty files are allowed;
- **directories**: shortform while they fit the 336-byte data fork, a single
  `XDB3` block, `XDD3` data blocks with a leaf1 block, or the `XEBE` node /
  leafn / free (`XDF3`) tree (two levels, up to ~250 000 entries);
- **symlinks**: local while they fit the inode, otherwise a single-block
  remote symlink with the v5 `XSLM` header (target up to 4040 bytes);
- **special files**: character/block devices (v5 `(major << 18) | minor`),
  fifos and sockets;
- **xattrs**: shortform attribute fork (suffix <=255 bytes, value <=255 bytes,
  total set <=328 bytes) in the `user.`, `trusted.` and `security.`
  namespaces;
- 255-byte UTF-8 names, uid/gid, permissions, 32-bit timestamps.

Limits: 32 MiB - 2 GiB, exactly 2 AGs; one bmbt level; directories at most two
node levels; xattrs shortform only; no `system.` xattrs. XFS has no file
compression, so none is implemented.

```yaml
schema: 1
format: xfs
size: 32M
options: { fs-size: 32M }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 32M
store rootfs.img ramfs xfs
```

## Verification

- `NyaFsTests/XfsWriterTests.cs` (16 tests): reader round-trip, empty volume,
  shortform/XDB3/XDD3/leaf/node directories (including 300- and 1500-entry
  trees), the single-block entry-count boundary, inline and bmbt (multi-extent,
  AG-spanning) files, local/remote symlinks, character/block devices, fifo,
  socket, shortform xattrs, the clean-log record, directory hash vectors,
  rejections, reader support for `XSLM` links / v5 rdev / xattrs, and the
  script `store` path.
- Oracle checks in WSL (kernel 6.18, xfsprogs 6.18) on a 40 MiB image with
  allocation capped at four blocks per run to force fragmentation: 300- and
  1500-entry directories, 64- and 384-extent bmbt files, a bmbt+xattr file,
  3-extent file, local 11/200-byte and remote 500-byte symlinks, char 1:3,
  block 8:1, fifo, socket and xattrs (`user.*`, `trusted.*`, `security.*`) on
  files, directories, the root, devices and symlinks:
  - `xfs_repair -n` clean before and after read-write use;
  - `hex_v5/crc_scan.py` reports **0 BAD** (1893 structures);
  - `xfs_logprint -t` reports the log state `<CLEAN>`;
  - read-write mount lists/reads 300/1500 entries, `readlink`/`stat` show the
    expected targets and device numbers, `getxattr` returns every value, and
    SHA-256/size of all files match;
  - creating files/directories and a new xattr, then unmounting, leaves
    `xfs_repair -n` clean and the data readable after remount.
- The same checks were run with 32/40/48/64 MiB images, including
  non-power-of-two `agblocks`.

## Limitations

- Hardlinks are supported (one inode, `di_nlink`); directories cannot be
  hardlinked. No reflink/rmap, quotas, realtime device or `bigtime`.
- No sparse/unwritten extents; one bmbt level; directories at most two node
  levels; xattrs shortform only (no attr leaf/remote-value forks).
- No `system.` xattrs. XFS does not provide file compression; use Btrfs,
  SquashFS or EROFS when space is the priority.
- Fixed geometry: 4 KiB blocks, 512-byte inodes, two AGs, 4 MiB log.
Manual reference generation and verification commands: [oracles.md](oracles.md).
