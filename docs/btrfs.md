# Btrfs

Btrfs images are read and written (`fs.btrfs`, alias `btrfs`). The writer builds
a fresh image ("first clean snapshot") rather than editing an existing volume:
there is no CoW history, no snapshots and no journal in the writer. The reader
replays a pending fsync tree log (`log_root`) in memory before building the
tree view.

## Reading

Read support covers:

- Single-device images with 4 KiB sectors and 4-64 KiB nodes, both checksum
  types that are common in the wild (CRC32C and SHA-256 are verified; xxHash64
  and BLAKE2b images are read without checksum verification).
- `SINGLE`, `DUP`, `RAID1`, `RAID1C3/C4` (first copy) and `RAID0`/`RAID10`
  chunk profiles. `RAID5`/`RAID6` images are rejected.
- The default subvolume (`"default"` entry of the root tree) and subvolumes /
  snapshots, which are exposed as directories inside their parent, exactly as
  a normal mount shows them.
- Inline and regular extents, holes and preallocated (zero-filled) extents,
  zlib, LZO and zstd compression, reflinked extents (shared data is read
  through the ordinary extent references).
- Symlinks (inline or regular data), character/block device nodes, fifos and
  sockets. Extended attributes (`XATTR_ITEM`) are reported for files,
  directories and the root. Hardlinks show up as separate files (the universal
  filesystem model has no inode identity), like the other builders here.
- **Tree log replay**: when the superblock has `log_root != 0`, the log root
  tree items `(TREE_LOG_OBJECTID, ROOT_ITEM, root_id)` point to per-subvolume
  log trees. Logged items are merged into the committed fs tree in memory
  (the image bytes are never modified): inode items (including the
  generation-zero existence rule), `DIR_LOG_INDEX`/`DIR_LOG_ITEM` key ranges
  (removing deleted or renamed committed entries), `DIR_INDEX`/`DIR_ITEM`
  additions/replacements, file extent items (replacing overlapping extents and
  truncating committed extents beyond the logged size), and xattr items.
  `BtrfsReader` exposes `LogTreePresent`, `LogTreeReplayed`,
  `LogTreeReplayedItems` and `LogTreeError`; a malformed/unreadable log is
  reported via `LogTreeError` + `IsComplete=false` and the reader falls back to
  the committed tree. Validated on a real dirty snapshot with fsync-committed
  modifies, appends, truncations, deletions, renames (files and directories),
  new files/subdirectories, symlinks, regular extents and xattrs.

Not exposed: Btrfs quota/verity metadata, send/receive streams, multi-device
volume concatenation and RAID5/6.

## Writing

The writer emits a static single-device image with mixed data/metadata block
groups (so `nodesize` must equal `sectorsize`, 4096), CRC32C checksums and
CRC32C data checksums in the checksum tree. There is no free-space tree,
no data-reloc transactions and no snapshots.

- Layout: system chunk at 1 MiB (4 MiB), mixed chunk from 5 MiB to the end of
  the image; the chunk tree lives in the system chunk, the fs/root/device/
  csum/uuid/data-reloc/extent trees and the file data live in the mixed chunk.
- The primary superblock is written at 64 KiB and backup copies at 64 MiB and
  256 GiB (when the image is large enough); the allocator keeps those 4 KiB
  regions free, so `btrfs rescue super-recover` can rebuild the primary from a
  backup.
- Trees are packed bottom-up with 4096-byte blocks, 25-byte leaf items and
  33-byte node pointers. Every metadata block is accounted for in the extent
  tree with a skinny `METADATA_ITEM` and an inline `TREE_BLOCK_REF`; every data
  extent gets an `EXTENT_ITEM` with an inline `EXTENT_DATA_REF`. The extent
  tree is re-laid out until its own block count and levels settle.
- Files up to 2048 bytes are stored inline; larger files use regular extents of
  up to 128 MiB (sector-aligned, split at 128 MiB), and empty files have no
  extent. With compression enabled each extent is capped at 128 KiB (the
  kernel's `BTRFS_MAX_COMPRESSED`) and stored compressed only when that is
  smaller; the data checksum tree gets crc32c per 4 KiB of the stored bytes
  (also for uncompressed extents). Directories store `DIR_ITEM`/`DIR_INDEX`
  pairs with indexes starting at 2 and a directory `i_size` of twice the sum of
  the name lengths (what `btrfs check` expects).

Supported entries: files, directories, symlinks (inline target), character and
block devices, fifos and sockets. Names up to 255 bytes, uid/gid preserved,
permissions in the low 12 bits. Extended attributes are written as
`XATTR_ITEM` records (name hashed like a directory entry) for files,
directories and the root; names are 1..255 bytes and a value must fit in one
tree block. Hardlinks become separate entries (the universal model has no inode
identity; archive hardlinks are recreated as regular entries).

Options:

- `label` — volume label, up to 255 bytes.
- `nodesize` — tree block size; the mixed-group writer supports 4096 only.
- `compression` — `none` (default), `zlib`, `lzo` or `zstd`; compresses regular
  file extents up to 128 KiB each when the result is smaller.

The image size comes from `Fs.FsSize` (`fs-size` / `set ramfs size`). Without a
size the writer picks a minimum of 16 MiB plus the content and grows the image
in memory if the metadata does not fit. Images are limited to 2 GiB (the writer
returns a `byte[]`).

The free-space tree is deliberately not written (`compat_ro_flags` = 0). It is
only an on-disk cache of free space; the extent tree is authoritative. Such
images mount read-write with the default `space_cache=v1` (the kernel may build
its v1 cache in the background), and mounting with `-o space_cache=v2` makes the
kernel create the free-space tree and set the `FREE_SPACE_TREE` /
`FREE_SPACE_TREE_VALID` compat-ro bits on the first read-write mount. Read-only
access never needs it.

```yaml
schema: 1
format: btrfs
size: 32M
options: { fs-size: 32M, label: "rootfs" }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 32M
set ramfs btrfs.label rootfs
store rootfs.img ramfs btrfs
```

## On-disk layout

- The superblock is 4096 bytes at offset 65536 (`0x10000`), with backup copies
  at 64 MiB and 256 GiB. Magic `_BHRfS_M` at `0x40`; the checksum covers bytes
  `[32, 4096)`.
- The system chunk array in the superblock (`0x32B`, size at `0xA0`) describes
  the chunks needed to read the chunk tree. The chunk tree (`CHUNK_ITEM` 228)
  then maps every logical address to a device offset. Chunk keys use
  `objectid = 256` and `offset = logical start`.
- Tree blocks start with a 101-byte header (checksum, fsid, bytenr, level,
  item count) and are checksummed over `[32, nodesize)`. Leaf items are 25-byte
  keys plus a data offset relative to the 101-byte header; internal nodes use
  33-byte key/child/generation records.
- The root tree (objectid 1) stores `ROOT_ITEM` (132) records. The filesystem
  tree (objectid 5) has `INODE_ITEM` (1), `DIR_ITEM`/`DIR_INDEX` (84/96),
  `INODE_REF` (12) and `EXTENT_DATA` (108) items. `ROOT_ITEM` embeds a full
  inode item, so `bytenr` is at `+176`, `root_dirid` at `+168` and `level` at
  `+238`.
- Directory entries are variable-length records: a 17-byte location key,
  transid, `data_len`, `name_len`, a file type byte and the name. Several
  entries can share one item; the reader walks them by that size.
- File extents are either inline (payload after the 21-byte header) or refer
  to a logical extent (`disk_bytenr`/`disk_num_bytes`/`offset`/`num_bytes`).
  Compression is per extent; the btrfs LZO stream is a sequence of 4-byte
  length-prefixed LZO1X segments, one sector each, with headers never crossing
  a sector boundary.

## Options and use

The plugin has no format options (read-only). The filesystem is detected by
the superblock magic and its checksum.

```text
load btrfs.img
ls /
extract /out
```

```yaml
schema: 1
format: btrfs
content: { dir: rootfs }
```

## Verification

- Fixtures are produced with `mkfs.btrfs` and a loop mount in WSL (btrfs-progs
  6.17, kernel 6.18), populated from a source tree, then checked with
  `btrfs check --readonly` and `btrfs restore`.
- `NyaFsTests/BtrfsTests.cs` decompresses the fixtures, verifies the tree
  against `manifest.json` (paths, types, modes, sizes, symlink targets, device
  numbers, SHA-256 of every file) and checks that the plugin imports the tree
  into the universal filesystem model.
- An independent Python checker (`F:\NYAFS\temp\btrfs\check_btrfs.py`) walks
  the chunk/root/filesystem trees, verifies every node checksum and key order,
  checks inode/directory consistency, modes, device numbers and file contents,
  and reports the compression types found:
  - `btrfs-basic.img` (128 MiB, 16 KiB nodes, subvolume + snapshot): 17 leaves,
    2628 items, 513 files, 9 directories.
  - `btrfs-mixed.img` (32 MiB, mixed block groups, 4 KiB nodes): zlib, LZO and
    zstd extents all decode to the source bytes.
- Fixtures: `NyaFsTests/Fixtures/btrfs/btrfs-basic.img.gz`,
  `btrfs-mixed.img.gz` and `manifest.json`. Generator:
  `tools/make_btrfs_fixture.py` (Linux/WSL, root).
- Writer tests build images in memory, read them back with the reader (files,
  directories, inline and regular extents, empty files, symlink target, device
  numbers, fifo, modes) and exercise the script `store` path.
- The writer output is checked with the real tools in WSL: `btrfs check
  --readonly` reports no errors and the images mount read-only with matching
  SHA-256 for every file:
  - 32 MiB image, 405 files (300 KB file, nested directories, 400-entry
    directory): clean check and mount.
  - 256 MiB image with a 150 MB file (two 128 MiB-capped extents): clean check,
    mount and content match.
  - Image built from a tar with symlink, fifo, character device 1:3 and
    hardlink entries: clean check, mount, `readlink`/`stat` show the expected
    targets and types.
  - 80 MiB image with `user.*` xattrs on the root, a directory and files, and a
    60 MB file spanning the 64 MiB mirror area: `btrfs check --readonly` is
    clean, mount shows every xattr value and the file SHA-256 matches; after
    zeroing the primary superblock, `btrfs rescue super-recover` restores it
    from the 64 MiB backup and the image checks clean again.
  - 32 MiB image built with `compression: zlib`, `lzo` and `zstd` (2 MB
    compressible text, 1 MB random data, 400 small files): clean check,
    `btrfs check --check-data-csum` also clean, the images mount and every
    SHA-256 matches. The kernel decompresses all three formats; the random file
    is automatically stored uncompressed.

- `NyaFsTests/BtrfsLogTests.cs` — 4 tests: a real dirty snapshot taken while
  mounted after fsyncs (modify, append, truncate, delete, rename file/dir,
  new file/dir, symlink, regular/inline extents, xattr) replays to the live
  state; clean fixtures report no pending log; plugin/BaseFsReader import;
  corrupt `log_root` falls back to the committed tree with `LogTreeError` +
  `IsComplete=false`. Fixture:
  `NyaFsTests/Fixtures/btrfs/btrfs-logtree-dirty.img.gz`.

## Limitations

- Tree log replay covers the common fsync-logged metadata (inodes, directory
  ranges/entries, extents, xattr additions); orphan-inode cleanup, xattr
  deletions not present in the log tree, quotas/relocation and snapshot
  history are not replayed. The writer never emits a log tree.
- One device; RAID5/6 rejected, RAID1 mirrors use the first stripe.
- Reading images larger than 1 GiB is not materialized by the pipeline (the
  reader takes a `byte[]`); writing is limited to 2 GiB.
- Checksums are verified for CRC32C and SHA-256 only.
- No Btrfs-specific metadata (subvolume UUIDs, received UUIDs, qgroups,
  free-space tree) in the universal model.
- The writer always uses mixed block groups with 4096-byte nodes, has no
  free-space tree, snapshots, subvolumes or journal. It produces a fresh
  filesystem, not an edited copy of an existing one; hardlinks are recreated as
  separate entries. Xattr values must fit in a single tree block; compressed
  extents are limited to 128 KiB.
Manual reference generation and verification commands: [oracles.md](oracles.md).
