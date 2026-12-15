# JFS / JFS2 (`fs.jfs`)

Read/write support for IBM JFS (the Linux `jfs` driver format, sometimes called
JFS2). Detected by the `JFS1` magic at byte offset `0x8000`.

```
load rootfs.jfs
load.sub disk.img partition1
```

Formats: `jfs` (alias `ibm-jfs`) and `jfs2` (alias `jfs-2`). They share the same
reader and writer and differ only in the superblock `s_version` field:

```
load rootfs.jfs
store rootfs.img ramfs jfs       # s_version = 1
store rootfs.img ramfs jfs2      # s_version = 2
```

Version 1 is the classic inline-log format, the same value `mkfs.jfs` writes when
the journal lives inside the aggregate (the default). Version 2 is the Linux-native
version marker that jfsutils writes for an external journal. The on-disk structures
are identical and this writer always uses an inline journal, so the Linux driver and
jfsutils accept both. `load` auto-detects either version as `Filesystem/jfs`.

## On-disk layout

JFS is little-endian. Metadata is organised as files:

- Primary superblock at `0x8000`, secondary at `AITBL_OFF + INODE_EXTENT_SIZE`.
- Aggregate inode table at the fixed `AITBL_OFF` (`0x8000 + 3 * 4096` for 4 KiB
  blocks); the aggregate inode map starts at `0x8000 + 4096`.
- The fileset inode map is the data of aggregate inode 16 (`FILESYSTEM_I`). It is
  read through that inode's xtree and contains a `dinomap` control page followed
  by 4 KiB IAG pages.
- A fileset inode number (`ino`) maps to `iagno = ino >> 12`, extent
  `(ino & 4095) >> 5` and slot `ino & 7`. Each IAG entry is a `pxd_t` pointing to
  a 32-inode, 16 KiB extent.
- File data is described by an xtree (`xad_t` extents: logical block, length,
  physical block). Directory contents are stored in a dtree B+-tree; small
  directories keep the whole tree inline in the inode, larger ones use
  `dtpage_t` pages addressed by the inode xtree.
- Symlinks shorter than 256 bytes are stored inline in `di_inline_all`.

The reader accepts block sizes from 512 to 4096 bytes (metadata pages are always
4096 bytes). The implementation follows `fs/jfs` from the Linux kernel and
jfsutils; `jfs_fsck` was used as the validation oracle.

## Writer

`JfsFsBuilder` creates a standalone JFS aggregate from the NyaFS tree: superblock,
aggregate inode map/table, a real dmap/dmapctl block allocation map, inline log,
fileset inode map/table, legacy (non-indexed) dtrees and xtrees. It handles
regular files, directories (inline, multi-page and multi-level external dtrees),
symlinks (inline and extent), character/block devices, FIFOs, sockets, sparse reads
and extended attributes (inline and out-of-line). Images are checked with
`jfs_fsck -n` and must be reported clean.

Directories are written with `JFS_DIR_INDEX` cleared (legacy dtree format), which
avoids the separate persistent directory index table while remaining fully
readable by the Linux driver and jfsutils. Large directories become a three-level
dtree (inline root, internal pages, leaf pages); separator keys continue across
page boundaries, as required by fsck.

## Notes

- Extended attributes are written and read; POSIX ACLs are not read or written.
  The NyaFS tree has no ACL model, so ACLs from a source image are dropped.
- Sparse/unwritten extents (`XAD_NOTRECORDED`) read as zeroes.
- The fileset inode map is described one `xad` per IAG page (the first `xad` also
  covers the control page). Up to 16 IAGs (65536 fileset inodes) fit directly in
  the inode's root-leaf xtree. Larger maps use an external xtree: an internal
  root points at leaf pages, each holding up to 254 `xad`s (one per IAG). The
  primary and secondary AIT copies of inode 16 get separate leaf pages, because
  `jfs_fsck` treats shared tree nodes as cross-linked blocks. This covers about
  16.6 million inodes; inode numbers themselves are 32-bit.
- Hard links are read as separate directory entries pointing to the same on-disk
  inode. Writing an image produces independent files, because the universal NyaFS
  tree stores no inode identity/link group (the same limitation applies to every
  other filesystem builder).

Reference: <https://jfs.sourceforge.net/> and
<https://github.com/pgiffuni/JFSfuse>.
Manual reference generation and verification commands: [oracles.md](oracles.md).
