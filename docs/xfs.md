# XFS

XFS v5 volumes are read and written (`fs.xfs`, alias `xfs`). The writer builds
a fresh "first clean snapshot"; it does not edit an existing filesystem.

## Reading

The reader supports v4 and v5, both byte orders, 4 KiB blocks, extents and
btree data forks, shortform/block/leaf/node directories, and reports files,
directories, symlinks, device nodes and hardlinks (as separate entries).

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
- all free space btrees and the inode btree are single-leaf trees; additional
  inode chunks are taken from AG0's free extent, and all AGF/AGI/sb counters
  (`fdblocks`, `icount`, `ifree`, `longest`, ...) are kept exact;
- every metadata buffer gets a CRC32C (superblock, AG headers, btree blocks,
  inodes, directory blocks), and the log gets mkfs's initial clean-unmount
  record. A fully zeroed log can make the kernel choose the "totally zeroed
  log" recovery path and hang on unmount after a large checkpoint, so the
  record is written explicitly.

Supported entries:

- regular files, including empty files; a file uses **one contiguous extent**
  stored inline in the inode (`forkoff = 0`, up to 21 inline extents; the
  writer only needs one);
- directories in shortform while they fit the 336-byte data fork, otherwise
  a single `XDB3` block with **at most 167 entries including `.` and `..`**;
- 255-byte UTF-8 names, uid/gid, permissions, 32-bit timestamps.

Limits: 32 MiB - 2 GiB, exactly 2 AGs, single-leaf btrees (up to 255 inode
chunks / 16320 inodes and 505 free extents per AG in practice), one extreme
per file. Larger directories, multi-extent files and directories with leaf/node
format are rejected with a clear error.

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

- `NyaFsTests/XfsWriterTests.cs` (9 tests): reader round-trip, empty volume,
  shortform and `XDB3` directories, the 165/166-user-entry capacity boundary,
  a 1 MiB file, rejection of symlinks/device nodes/fifos/sockets/long and
  duplicate names/too-small images, the clean-log record, directory hash
  vectors, and the script `store` path.
- Oracle checks in WSL (kernel 6.18, xfsprogs 6.18) on a CLI-built 32 MiB image
  (125 files, nested dirs, 120-entry block directory, 1 MiB and 70 KB files,
  200-character name):
  - `xfs_repair -n` clean, `hex_v5/crc_scan.py` reports **0 BAD**;
  - read-only mount: SHA-256 and size of every file match the source tree;
  - read-write mount: new files and directories (including a 50-file directory)
    are created, the unmount is clean, `xfs_repair -n` is clean again and all
    old/new files read back.
- The same checks were run with 40, 48 and 64 MiB images (including
  non-power-of-two `agblocks`) and with a 120-entry `XDB3` directory and
  multi-hundred-KB files.

## Limitations

- No symlinks, device nodes, fifos, sockets or hardlink identity; files and
  directories only.
- One extent per file; directories limited to shortform or one `XDB3` block
  (167 entries). Leaf/node directories and bmbt data forks are not written.
- No xattrs, sparse/unwritten extents, quotas, realtime device, reflink or
  rmap.
- Fixed geometry: 4 KiB blocks, 512-byte inodes, two AGs, 4 MiB log.
