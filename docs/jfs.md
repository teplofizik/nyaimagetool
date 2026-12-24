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

## Journal replay

When the aggregate uses the default inline log (`JFS_INLINELOG`, `0x800` in
`s_flag`) and `s_logpxd` points inside the volume, `JfsReader` opens the
journal superblock in log page 1 (magic `0x87654321`, version ≤ 1, geometry
matching the aggregate block size). State `LOGREDONE` (`1`) means the log is
clean and no replay is performed. Otherwise the journal is dirty and its
transactions are replayed into a copy of the image; the caller's `byte[]` is
never modified.

Replay reads the log pages backwards from the end of the log:

- Each log page has an 8-byte header and an 8-byte trailer with the page
  sequence number and `eor` end-of-record offset; `findEndOfLog()` uses the
  same binary search as jfsutils and reconciles partially written header/
  trailer pairs.
- Records are 36-byte little-endian `lrd` descriptors followed by after-image
  data. Reading starts at `logEnd` and stops at the newest `LOG_SYNCPT`
  (`sync == 0`) or at the address named by a `LOG_SYNCPT` with a non-zero
  `sync` field (older records are already checkpointed).
- `LOG_COMMIT` adds the transaction id to the committed set. A record is
  applied only for a committed transaction; its `backchain == 0` record
  removes the commit entry. Uncommitted tail transactions are ignored.
- `LOG_REDOPAGE` carries a fileset/inode, a redo type, `l2linesize` and a
  target `pxd_t` page extent. The payload is a sequence of after-image
  segments; each segment is followed by a 4-byte `lvd` (`offset`, `length`
  in line units) and the segments are parsed backwards exactly like jfsutils.
  Supported redo types are `LOG_INODE` (128-byte dinode lines), `LOG_DTREE`
  (32-byte slots), `LOG_XTREE` (16-byte XAD slots, clearing `XAD_NEW`/
  `XAD_EXTENDED`), the `LOG_BTROOT` variants (inode root offsets), `LOG_DATA`
  (16-byte lines) and generic page line segments. Segments are applied
  newest-first and only to bytes not already replaced by a newer record.
- `LOG_NOREDOPAGE` and `LOG_NOREDOINOEXT` register page filters that suppress
  older after-images for the affected page(s), matching the LIFO filters used
  by logredo.
- `LOG_UPDATEMAP` is parsed but ignored: it only updates the aggregate block
  map, not file metadata or data.

`JfsReader` exposes `JournalPresent`, `JournalDirty`, `JournalReplayed`,
`JournalReplayedBlocks`, `JournalError` and `IsComplete` (`IReadCompleteness`).
An invalid journal superblock, page header/record range, or after-image
segment sets `JournalError`, `IsComplete=false`, `JournalReplayed=false` and
falls back to the committed image. `JournalReplayedBlocks` counts the
distinct target pages patched in the replay copy.

Limitations: only the inline log is replayed (external log devices are not
opened); allocation-map side effects of `LOG_INODE`, `LOG_NOREDOINOEXT` and
`LOG_UPDATEMAP` (IAG/inode-map and dmap updates) are not re-applied; the
`NoRedoFile` filter and root-specific NoRedoPage slots are approximated by a
page-wide filter; record lengths must be a multiple of 4 as written by the
kernel/JFS utilities. The writer still creates a clean `LOGREDONE` journal.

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
