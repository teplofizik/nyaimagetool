# DragonFly BSD HAMMER (HAMMER1) (`fs.hammer1`, read/write)

HAMMER1 (often called HAMMER) is the original DragonFly BSD filesystem,
predecessor of HAMMER2.  This plugin implements single-volume HAMMER1 reading
and creation of fresh volumes with the version-7 (CRC32C) on-disk format.

- Plugin: `fs.hammer1` (format `hammer1`, aliases `hammer1`, `hammer`,
  `dragonfly-hammer`, `dfly-hammer`, `h1`, `dragonfly-hammer1`; extension
  `hammer1`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/Hammer1Format.cs`, `Hammer1Reader.cs`,
  `Hammer1Writer.cs`, `Hammer1FilesystemPlugin.cs`.
- Fixtures (`NyaFsTests/Fixtures/hammer1/`):
  - `hammer1-empty-64m.img.gz` — real empty 64 MiB image built with
    `newfs_hammer -f -u 8m -L TEST` (DragonFly utils port `kusumi/lh1`);
  - `hammer1-independent.img.gz` — independently built populated image from
    `hammer1_tool.py gen`.
- Checker/builder: `tools/checkers/hammer1/hammer1_tool.py`.
- Tests: `NyaFsTests/Hammer1Tests.cs` (7 tests).

## Volume layout

- 16 KiB filesystem buffers and 8 MiB big-blocks.  Offsets are 64-bit zone
  addresses (`zone << 60 | vol << 52 | offset`); zones 8..11 (B-Tree, meta,
  large data, small data) are actually zone-2 buffer addresses, so physical
  offset = `vol_buf_beg + low52(offset)`.
- Volume header at offset 0 (1928 bytes used, 16 KiB buffer):
  - signature `0xC8414D4DC5523031` (`HAMMER_FSBUF_VOLUME`), version 7,
    `vol_count=1`, root volume 0, label[64], fstype UUID
    `ac63dc61386edc11851301301bb8a9f5` ("DragonFly HAMMER");
  - boot area at 256 KiB, memory log at 288 KiB, buffer area from
    `vol_buf_beg = 0x88000` to `vol_buf_end` (16 KiB aligned);
  - volume CRC is CRC over bytes 0..155 XOR CRC over bytes 160..1927
    (the CRC field itself is skipped); `newfs_hammer` writes 0 here and the
    reader accepts either 0 or a matching CRC, the writer emits a valid CRC;
  - 16 block maps (40 bytes each at offset 264): undo map (zone 3),
    freemap map (zone 4), and direct zones 8..15.  Each has a CRC32C over
    the first 36 bytes.  `newfs_hammer` updates zones 8/9 `next_offset`
    after formatting without refreshing the block-map CRC; the checker
    accepts the pre-allocation CRC too;
  - 128-entry `vol0_undo_array` at offset 904 with zone-2 addresses of the
    UNDO FIFO big-blocks (unused entries `-1`).
- **Freemap**: zone-4 block map points at an 8 MiB layer-1 block (block 0)
  whose entry 0 points at an 8 MiB layer-2 block (block 1), followed by the
  UNDO big-blocks, then the first B-Tree/meta/data big-blocks.
  - Layer-1 entries (32 bytes): `blocks_free`, zone-2 `phys_offset` of the
    layer-2 block or `-1` (unavailable), reserved, `layer2_crc`, CRC over
    first 28 bytes;
  - Layer-2 entries (16 bytes): allocated zone (0 free, 15 unavailable),
    `append_off`, signed `bytes_free`, CRC over first 12 bytes.
- **UNDO FIFO**: zone 3, at least one 8 MiB big-block in this implementation
  (newfs uses 64 by default = 512 MiB, and warns below 50 GB volumes).
  Each 512-byte slot is a dummy FIFO record: head (`0xC84E`, type `0x0041`,
  size 512, sequence number, CRC = CRC(head[0..11]) XOR
  CRC(bytes[16..511])) and tail (`0xC74F`, type `0x0041`, size 512) at
  offset 504.
- **B-Tree** (`vol0_btree_root`, zone 8): 4 KiB nodes (64-byte header and 63
  64-byte elements; node header CRC covers bytes 4..4095).  Header fields:
  parent zone-8 address, count, type `'L'`/`'I'`, mirror_tid.  Nodes are
  allocated from one 8 MiB B-Tree big-block (up to 2048 nodes).  Leaf
  elements type `'R'` contain a 40-byte base key (localization, obj_id,
  create_tid, delete_tid, rec_type, obj_type, btype), data offset/length and
  data CRC.  Internal nodes hold up to 62 child elements plus a right-boundary
  element with btype 0; the root's first element is the minimal boundary
  `(loc=0, obj_id=min, key=min, create_tid=1, delete_tid=1)` and its final
  boundary is `(loc=0xffffffff, obj_id=max, key=max, create_tid=max,
  delete_tid=0, rec_type=0xffff)`.  Elements are ordered by
  `(localization, obj_id, rec_type, key, create_tid)`.
- **Records**: localization 1 is inode-localized (`obj_localization |
  LOCALIZE_INODE`), localization 2 is misc (`| LOCALIZE_MISC`).
  - `INODE` (rec_type 1): 128-byte `hammer_inode_data` — version, mode,
    uflags, rmajor/rminor, ctime, parent obj id, uid/gid UUIDs (unix id u32
    at UUID+12), obj_type, cap_flags, nlinks, size, inline symlink[24],
    mtime, atime.  Timestamps are microseconds since the Unix epoch; the
    inode data CRC covers only the first 112 bytes (before mtime/atime).
  - `PFS` (0x15, loc 2, obj_id 1, key 0): 292-byte `hammer_pseudofs_data`
    with label at offset 80.
  - `DIRENTRY` (0x11, loc = directory localization, obj_id = parent inode
    id, key = directory namekey): 16-byte header (`child obj_id`,
    localization, reserved) plus the name bytes.  Version-7 directories set
    `cap_flags = DIR_LOCAL_INO | DIRHASH_ALG1` (0x05), so their entries are
    in localization 1.  `namekey1 = (crc32(name) & 0x7fffffff) << 32`
    (0 becomes `0x100000000`); the writer increments the key within the
    32-bit collision space.
  - `DATA` (0x10, loc 2, key = end offset, data_len = chunk length):
    chunks of up to 16 KiB; data in zone 10 (large data, exactly 16 KiB)
    or zone 11 (small data, shorter).  File size is in the inode.
  - `FIX` (0x14, loc 2, key 1): long symlink target bytes (inodes store
    targets up to 24 bytes inline in `ext.symlink`).
- **Hardlinks**: several directory entries reference the same inode
  `obj_id`; `nlinks` is the number of references.  Directories cannot be
  hardlinked.  Devices/FIFO/socket use obj types 5/6/4/9 with
  `rmajor/rminor`; regular files are type 2, symlinks type 7.

## Reader

`Hammer1Reader(byte[]/ImageData)` works on memory or store-backed images:

- validates the volume signature, fstype UUID, single root volume,
  geometry and optional volume CRC, then walks the B-Tree from
  `vol0_btree_root`; verifies node CRCs, parent pointers, record data CRCs
  (112 bytes for inodes, full payload for other records);
- version 7 uses CRC32C; versions 1..6 fall back to standard CRC32;
- collects active (`delete_tid=0`) PFS0 records, ignores historical/deleted
  records, PFS ids other than 0, and unknown record types, and reconstructs
  inodes, directories (sorted by name), data chunks (latest `create_tid` per
  start offset), long symlinks, devices/FIFO/socket, `nlinks` and timestamps;
- exposes root owner/mode, directory identities `hammer1:<objid>`,
  `IsComplete=false` on CRC/missing-child/tree/name errors; missing or
  corrupt root node/inode throws `InvalidOperationException`.

Limitations: single volume, only PFS 0; no snapshots, history, UNDO replay,
xattrs/ACLs, quota/PFS management, or old-version directory hash variants
(only the version-7 `namekey1` layout is produced; the reader does not need
to compute hashes for lookups).  Versions 1..6 CRC handling is implemented but
only version-7 images were validated.

## Writer

`Hammer1Writer` builds a fresh version-7 volume in memory (`RawStream`; the
inherited `WriteFsTo` also works):

- Options (prefix `hammer1`):
  - `label`: volume/PFS label (UTF-8, 1..63 bytes);
  - `size`: volume size (64..512 MiB, 16 KiB aligned; default 0 = `FsSize`
    or 64 MiB);
  - `undo`: UNDO FIFO size in 8 MiB units (default 0 = one 8 MiB block;
    8..1024 MiB).
- Layout: layer-1 and layer-2 freemap blocks, UNDO block(s), one B-Tree
  big-block, one meta big-block, then one large-data and/or small-data
  big-block as needed.  A 64 MiB volume has 7 usable big-blocks, so a tree
  needing both data zones exactly fills it; larger trees can use up to 8 MiB
  per zone and up to 2048 B-Tree nodes.
- Every inode record, PFS record (root only), directory-entry record, file
  DATA chunk (16 KiB) and long-symlink FIX record is written with CRC32C and
  one transaction id (`create_tid=0x100000001`, `next_tid=0x100000000`,
  matching newfs); B-Tree leaves hold up to 63 records and internal nodes up
  to 62 children with boundary elements and parent pointers.  All
  `volu`-style statistics (`stat_bigblocks`, `stat_freebigblocks`,
  `stat_inodes`) and block-map `next_offset` values are updated.
- Supports files/directories/symlinks/devices/FIFO/socket and hardlinks
  (shared inode, alias directory entries, `nlinks`).  Empty files have no
  DATA records; short symlinks <=24 bytes use inline storage.
- Rejects xattrs, empty/`.`/`..`/NUL/slash names, names >255 UTF-8 bytes,
  duplicate names, empty/NUL/>65535-byte symlink targets, directory hardlinks,
  mismatched hardlink types, invalid labels, sizes outside 64..512 MiB,
  invalid undo sizes, content that does not fit the available zones,
  directory depth >64 and too many B-Tree nodes.

## Validation

- Real `newfs_hammer -f -u 8m -L TEST` image (64 MiB, 25 MiB non-zero,
  gzip 249 KiB) is parsed by `hammer show`, `hammer checkmap`, the Python
  checker and `Hammer1Reader`.
- Independent `hammer1_tool.py gen` builds a populated 64 MiB image (root +
  48+ nodes: UTF-8/long names, 40-entry directory, 40 KB file across large
  and small data zones, short/long symlinks, hardlink, char/block/FIFO/socket,
  nested and empty directories); it passes the Python checker and is read by
  `Hammer1Reader`.
- C# writer output for the full test tree (196 records, 71 inodes, 52 files,
  14 dirs, 2 symlinks, 3-way hardlinks, 10-level depth, all special types)
  passes:
  - `hammer -f <img> show` (all node/element flags good, no `error=`),
  - `hammer -f <img> checkmap` (freemap/B-Tree/UNDO accounting),
  - `hammer1_tool.py check` (independent Python parser checking volume CRC,
    block maps, layer-1/layer-2, UNDO FIFO CRCs, B-Tree node/data CRCs,
    sorting, hardlink counts, file SHA-256, symlinks/devices).
- No DragonFly kernel module or mount/FUSE oracle exists in this WSL
  environment (`lh1`'s `mount_hammer` has its mount syscall stubbed out), so
  validation relies on the real `newfs_hammer`/`hammer` utilities and the
  independent Python implementation.
