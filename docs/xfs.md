# XFS

XFS v5 volumes are read and written (`fs.xfs`, alias `xfs`). The writer builds
a fresh "first clean snapshot"; it does not edit an existing filesystem.

## Reading

The reader supports v4 and v5, both byte orders, 4 KiB blocks, extents and
btree data forks, shortform/block/leaf/node directories, symlinks (including
v5 remote `XSLM` blocks), device nodes (v5 `(major << 18) | minor` encoding),
shortform/leaf/leafn/node extended attributes with remote value blocks, and
inobt records with sparse inode chunks (`ir_holemask`). Hardlinks are exposed
as separate entries.

### Log (journal) replay

The reader replays a dirty internal XFS log in memory before building the
tree; the source image bytes are never modified. The log location comes from
`sb_logstart` (packed AG/block number) and `sb_logblocks`. The log ring is
scanned for valid v2 log record headers, the active chain is located by LSN,
and the last record determines whether the log is clean (an unmount record)
or needs recovery (`h_tail_lsn` gives the first record to replay). Record
data is unpacked from the per-sector cycle stamps (`h_cycle_data` and
extended headers), transactions are reassembled from `xlog_op_header`s, and
redo items are applied in order: `XFS_LI_INODE` (inode core with
`bigtime`/`nrext64`, data/attr local-data, extent-list and device forks) and
`XFS_LI_BUF` (128-byte dirty bitmap regions for metadata buffers, including
the special inode-buffer `di_next_unlinked` handling and cancelled-buffer
records). Newly allocated inodes, modified extents/truncations, shortform
and block directories, xattrs and symlinks are all reflected.

Public state on `XfsReader`:

- `IsComplete` (`IReadCompleteness`) - false when log replay failed;
- `LogPresent`, `LogDirty`, `LogReplayed`, `LogReplayedItems`, `LogError`.

A malformed or unsupported dirty log sets `LogError` and `IsComplete=false`
and falls back to the committed on-disk tree.

Replay supports Linux little-endian log records with `INODE` and `BUF` redo
items. It does not implement continued log operations / transactions split
across records, btree-root inode forks (`DBROOT`/`ABROOT`), intent/done items
(`EFI`/`EFD`, `RUI`/`RUD`, `CUI`/`CUD`, `BUI`/`BUD`, `ATTRI`/`ATTRD`,
`IUNLINK`, `ICREATE`, quota items, `XMI`/`XMD`), external logs or big-endian
log formats; encountering these returns an error and falls back to the
committed image. Log record CRCs and on-disk metadata-buffer LSN skip rules
are not verified. The writer still emits a clean log.

## Writing

The writer emits a **v5 (CRC) filesystem** with this fixed feature set:

```
crc=1, finobt=0, rmapbt=0, reflink=0, inobtcount=0, bigtime=0,
sparse=0, nrext64=0
```

With `xfs.sparse true` the writer sets `SPINODES`
(`features_incompat = 0x3`), `versionnum = 0xB4B5`, `inoalignmt = 8` and
`spino_align = 4`, and keeps dense 64-inode chunks (`ir_holemask = 0`), as
mkfs does. Default output (sparse off) is unchanged.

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
  empty files are allowed; sparse files preserve logical gaps as holes and
  Unwritten extents (`XFS_BMAPI_UNWRITTEN`, bit 63 in the startoff word), and
  the reader/writer carry those ranges through `FilesystemEntry.FileRanges` /
  `FilesystemItem.File.FileRanges`;
- **directories**: shortform while they fit the 336-byte data fork, a single
  `XDB3` block, `XDD3` data blocks with a leaf1 block, or the `XEBE` node /
  leafn / free (`XDF3`) tree (two levels, up to ~250 000 entries);
- **symlinks**: local while they fit the inode, otherwise a single-block
  remote symlink with the v5 `XSLM` header (target up to 4040 bytes);
- **special files**: character/block devices (v5 `(major << 18) | minor`),
  fifos and sockets;
- **xattrs**: shortform attribute fork while the set fits; otherwise a real v5
  attribute fork (`di_aformat = 2`, attr extent map) with hash-sorted
  `ATTR3_LEAF` blocks, an `ATTR3_NODE` block when more than one leaf is needed,
  and `ATTR3_RMT` remote value blocks for values that do not fit in a leaf
  entry (up to 64 KiB, multi-block). Every block carries the v5
  `owner/blkno/uuid/lsn` and CRC32C; `di_anextents`/`di_nblocks` include the
  attribute blocks. Namespaces `user.`, `trusted.` and `security.`;
- 255-byte UTF-8 names, uid/gid, permissions, 32-bit timestamps.

Limits: 32 MiB - 2 GiB, exactly 2 AGs; one bmbt level; directories at most two
node levels; xattrs may use shortform, leaf/node and remote values, but the
attribute extent map must fit the inode (no attribute btree, `di_aformat=3`);
no `system.` xattrs. XFS has no file compression, so none is implemented.

Options: `xfs.name` (volume label, <=12 bytes), `xfs.sparse` (sparse inode
chunks, default false) and `xfs.sparse-files` (file Hole/Unwritten policy:
`auto` default preserves source ranges, `true` generates holes for all-zero
blocks when the source has no sparse ranges, `false` writes dense).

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
- `NyaFsTests/XfsAttrTests.cs` (10 tests): shortform boundary (255 vs 256),
  leaf + remote values (256/4096/65536 bytes), multi-leaf node on a file,
  directory, symlink and the root, namespaces/space/UTF-8 names, hardlink
  shared inode + xattr, the `xfs.sparse` option through the builder/plugin/
  pipeline, reading a real `mkfs.xfs -i sparse=1` image (120 + 300 attrs,
  64 KiB values, root 5000-byte value), and load→store→read.
- Independent oracle on a CLI-built 32 MiB image (122 xattrs, 256/4096/5000
  byte values, `xfs.sparse true`): `xfs_repair -n` rc=0, `xfs_db` reports
  `features_incompat = 0x3`, `inoalignmt = 8`, `spino_align = 4`; ro mount,
  `os.listxattr`/`getxattr` return all 122 names and SHA-256 of every value
  matches.
- `NyaFsTests/XfsLogTests.cs` (4 tests): a real dirty 320 MiB XFS v5 snapshot
  captured while mounted after fsync changes (modify, append, truncate,
  delete, rename file and directory, new files/directories, symlink, xattr
  add, inline/regular/attr extents) replays to the live state; clean fixtures
  have no dirty log; plugin import of the replayed tree (`ReadComplete`);
  corrupting a log item makes replay fail with `LogError`/`IsComplete=false`
  and falls back to the committed on-disk tree. Fixture:
  `NyaFsTests/Fixtures/xfs/xfs-log-dirty.img.gz`, generated by
  `tools/make_xfs_logtree_fixture.py` (mkfs.xfs 6.18 / kernel 6.18 in WSL;
  expected state verified by mounting the snapshot).
- `NyaFsTests/SparseFilesTests.cs` — real `xfs_v5_sample` range readback
  (`sparse.bin` all-hole, `frag.bin` hole), XFS Hole + Unwritten round-trip,
  plugin import/rewrite, `auto`/`true`/`false` policies, plus matching ext4
  and ext2/ext3 cases; `xfs_repair -n` clean on a sparse/unwritten XFS image.
- Reference fixture: `NyaFsTests/Fixtures/xfs/xfs-attrs-sparse.img.gz`
  (320 MiB mkfs image, sparse=1, large/many attrs).

## Limitations

- Hardlinks are supported (one inode, `di_nlink`); directories cannot be
  hardlinked. No reflink/rmap, quotas, realtime device or `bigtime`.
- Sparse/unwritten file ranges are block-granular (including a zero-filled
  final partial block as a hole); `xfs.sparse-files` defaults to `auto`
  (preserve source Hole/Unwritten ranges), `true` generates holes for zero
  blocks only when the source has no sparse ranges, `false` writes dense.
  `xfs.sparse` remains the independent inode-chunk SPINODES feature. One bmbt
  level; directories at most two node levels.
- No attribute btree (`di_aformat=3`): the attribute extent map must fit the
  inode, so extreme fragmentation is rejected instead of producing a corrupt
  image. The reader handles one-level attribute btrees only.
- Attribute values are capped at XFS's 64 KiB limit; the reader does not verify
  attr-block CRC/owner/uuid and skips `XFS_ATTR_INCOMPLETE` entries.
- `xfs.sparse` writes dense 64-inode chunks only (no partial chunks); the
  reader decodes kernel `holemask` records.
- No `system.` xattrs. XFS does not provide file compression; use Btrfs,
  SquashFS or EROFS when space is the priority.
- Fixed geometry: 4 KiB blocks, 512-byte inodes, two AGs, 4 MiB log.
- Dirty log replay covers the common fsync-style `INODE`/`BUF` redo items
  (see [Log (journal) replay](#log-journal-replay)); intent/done items,
  continued transactions, btree-root forks, non-LE logs and CRC/LSN skip
  verification are not implemented. Writer output is always a clean log.
Manual reference generation and verification commands: [oracles.md](oracles.md).
