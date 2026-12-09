# Btrfs

Btrfs images are read (`fs.btrfs`, alias `btrfs`). Writing is not supported: a
Btrfs writer would have to build the chunk/root/extent trees, checksums and
allocation groups from scratch, and vendor images do not need it (unlike
ext/SquashFS they are rare in firmware).

## Scope

Supported:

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
  sockets. Hardlinks show up as separate files (the universal filesystem model
  has no inode identity), like the other builders here.

Not exposed: extended attributes, Btrfs quota/verity metadata, send/receive
streams, multi-device volume concatenation and RAID5/6.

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

## Limitations

- Read-only.
- One device; RAID5/6 rejected, RAID1 mirrors use the first stripe.
- Images larger than 1 GiB are not materialized by the pipeline; the reader
  takes a `byte[]`.
- Checksums are verified for CRC32C and SHA-256 only.
- No xattrs or Btrfs-specific metadata (subvolume UUIDs, received UUIDs, qgroups,
  free-space tree) in the universal model.
