# ext2 / ext3 / ext4

ext2, ext3 and ext4 are read and written (`fs.ext2`, `fs.ext3`, `fs.ext4`).
ext2/ext3 keep their legacy layout; **ext4 writes the modern mke2fs default
profile** (256-byte inodes, extents, 64-bit descriptors, metadata checksums,
flex_bg, sparse_super, resize_inode, orphan_file).

## Writer

- **ext2**: 128-byte inodes, 32-byte group descriptors, block maps (direct +
  indirect).
- **ext3**: ext2 layout plus an empty JBD2 journal (inode 8).
- **ext4**:
  - 256-byte inodes (`s_inode_size = 256`, `s_min/want_extra_isize = 32`,
    `i_extra_isize`, `i_crtime`/nsec);
  - features: `has_journal ext_attr resize_inode dir_index orphan_file filetype
    extent 64bit flex_bg metadata_csum_seed sparse_super large_file huge_file
    dir_nlink extra_isize metadata_csum` plus `signed_directory_hash`
    (`s_flags = 0x1`) — identical to `mke2fs -t ext4` 1.47.2; `inline_data` is
    added only with the `ext4.inline-data` option. `dir_index` is a real htree:
    directories that fit one block stay linear, larger ones get a
    `dx_root`/`dx_node`/leaf tree (HALF_MD4, up to two levels);
  - **64bit**: 64-byte group descriptors (`s_desc_size = 64`), high halves of
    the bitmap/inode-table/free counters, `s_blocks_count_hi`;
  - **metadata_csum** (`crc32c`): `s_checksum_type = 1`, deterministic
    `s_checksum_seed = crc32c(~0, UUID)`, `s_checksum`; group-descriptor
    checksums; inode checksums (ino + generation); block/inode bitmap
    checksums; extent-tree block checksums; directory-block checksums (12-byte
    `0xDE` tail); xattr-block checksums; backup superblocks;
  - extents for files (inline, depth-1 index when needed), multi-block
    directories with `filetype`, normal/special files, symlinks, xattrs,
    hardlinks (shared inode), timestamps (`i_crtime` included);
  - names are stored as UTF-8 (their **byte** length is used, up to 255
    bytes), so non-ASCII names round-trip byte-exactly (fixed in 1.23.0);
  - **inline_data** (option `ext4.inline-data`, default off): files up to 128
    bytes keep the first 60 bytes in `i_block` and the rest in the
    `system.data` inode-body xattr (`i_inline_size = 60 + e_value_size`),
    `i_blocks = 0`, `EXT4_INLINE_DATA_FL`; inline directories store `..` in
    `i_block[0..3]` plus two dirent areas (56 + 68 bytes) and synthesize
    `.`/`..`; larger files/directories fall back to extents/blocks;
  - **sparse files / unwritten extents** (option `ext4.sparse-files`:
    `auto` default, `true`, `false`): the reader reports holes (extent gaps or
    zero classic block-map pointers) and uninitialized extents (`ee_len >
    32768`) in `FilesystemEntry.FileRanges`; the writer consumes
    `FilesystemItem.File.FileRanges` through `IFilesystemSparseBuilder`, skips
    hole blocks and encodes Unwritten extents as `ee_len = 32768 + len`
    (ext2/ext3 represent holes with zero block-map pointers and degrade
    Unwritten to Hole). `auto` preserves source ranges, `true` generates holes
    for all-zero blocks when the source has no sparse ranges, `false` ignores
    ranges and writes dense data; sparse/unwritten files bypass `inline_data`;
  - device nodes use the kernel `old_encode_dev` encoding
    (`(major << 8) | minor`, major ≤ 0xFFF, minor ≤ 0xFF), fixed in 1.23.1;
  - **flex_bg** (`s_log_groups_per_flex = 4`): all block bitmaps, inode bitmaps
    and inode tables of a flex group are packed into its first group, exactly
    like mke2fs (the group-descriptor pointers are unchanged, only the block
    placement); single-group flexes keep the 16-block table stride;
  - **sparse_super**: backup superblocks/GDTs only in groups 0, 1 and powers of
    3/5/7; the first block of other groups is ordinary allocatable space;
  - **resize_inode**: unlinked inode 7 with `s_reserved_gdt_blocks`
    (256 for multi-group volumes, 63 for 8 MiB) reserved in group 0 and
    referenced by its double-indirect block, so the volume can be grown;
  - **orphan_file**: unlinked inode 12 (`s_orphan_file_inum`) with
    `i_size = 32 × block_size` zeroed blocks and a valid orphan-file tail;
  - `large_file`, `huge_file`, `dir_nlink` bits with the standard 512-byte
    `i_blocks` semantics; `signed_directory_hash` (r5 hash with signed chars);
  - **htree (`dir_index`)**: a directory that exceeds one block gets
    `EXT4_INDEX_FL` (0x1000); block 0 is a `dx_root` (fake dirent, `dx_root_info`
    with `hash_version = 1` (HALF_MD4), `info_length = 8`, `indirect_levels`,
    hash-sorted `dx_entry` array whose first hash field carries `{limit, count}`,
    and an 8-byte `dx_tail`); leaves are normal dirent blocks with the 12-byte
    dirent tail; one `dx_node` level is added when the root cannot address all
    leaves (at most two levels, >1.5M names). `s_def_hash_version = 1`,
    `s_hash_seed = 0` (MD4 default state), dx checksum is
    `crc32c(seed→ino→gen, block[0 .. count_offset + count*8), dt_reserved, 0)`
    with `dt_reserved = 0xDE00000C`; inline directories convert
    inline → linear → htree;
  - geometry follows mke2fs: `s_inodes_per_group` from the inode ratio,
    `s_blocks_count` equals the block count, reserved-GDT count scaled by
    volume size.
- Ext2/ext3 byte layout is preserved (no checksum/64bit features, 32-byte
  descriptors, zero dirent type bytes).

## Reader

- Parses ext2/ext3/ext4, 128/256-byte inodes, 32/64-byte group descriptors,
  64-bit block numbers, extents and block maps, inline and external xattrs.
- Reads `inline_data` files and directories in both the `i_block` and
  `system.data` forms; `system.data` is never exposed as a user xattr.
- Directory content is walked block-by-block so the `metadata_csum` dirent
  tail is not treated as a terminator.
- Reads real mke2fs-default images: flex_bg metadata locations, sparse_super
  backup groups, unlinked `resize_inode`/orphan-file inodes, 256-byte inodes,
  `s_orphan_file_inum` and signed directory hashes. Unlinked reserved inodes
  are not listed.
- **metadata_csum verification** is performed lazily on the read paths:
  superblock (checked at open, including `s_checksum_type = 1`), group
  descriptors, block/inode bitmaps (skipping `BLOCK_UNINIT`/`INODE_UNINIT`
  groups, whose stored checksum is zero), inodes (inode number + generation;
  all-zero unused inodes tolerated), linear directory and htree leaf blocks
  (`ext4_dir_entry_tail`), `dx_root`/`dx_node` blocks (`dx_tail`), extent-tree
  blocks (`et_checksum`), and external xattr blocks. `Ext2FsReader` implements
  `IReadCompleteness`: `IsComplete` becomes false and `ChecksumErrors`/
  `ChecksumErrorCount` report the mismatches (the image is still read without
  modification). `VerifyMetadataChecksums()` does a full scan of every group
  and in-use inode (extent trees, directories, xattr blocks) and returns
  `IsComplete`; flags/bitmaps/inodes/config are honored, e.g. `INLINE_DATA` is
  covered by the inode checksum.
- **JBD2 journal replay**: before the filesystem superblock is opened, an
  internal journal (`s_journal_inum`, normally inode 8) is inspected. If its
  JBD2 superblock is valid and `s_start != 0`, committed transactions are
  replayed into an in-memory block overlay (`BlockOverlayStore`) and the reader
  continues from that overlay; the source image/store is never modified.
  Supported: journal superblock v1/v2, legacy no-checksum journals (ext3) and
  checksum v3 (64-bit block numbers optional), descriptor tags with/without
  UUID, escaped data blocks, revoke blocks, interrupted/uncommitted tails
  (ignored) and descriptor/tag/commit/journal-superblock CRC32C checks.
  `Ext2FsReader` exposes `JournalPresent`, `JournalDirty`, `JournalReplayed`,
  `JournalReplayedBlocks` and `JournalError`; a dirty journal that cannot be
  replayed sets `IsComplete` to false and keeps the original store. Checksum v2
  journals, fast commits and external journals are reported as unsupported.
- Indexed (htree) directories
  are enumerated through the dx index (root → nested `dx_node` levels → leaf
  blocks, skipping fake dirents and `dx_tail`); a root that is not a valid
  `dx_root` falls back to the linear block scan. Reading is enumeration-based
  (no hash lookup).

## Verification

- `NyaFsTests/Ext4FeatureTests.cs` — 6 tests: modern feature bits, checksums
  for directories/extents/xattrs, multi-block group descriptors, a 300-entry
  directory + extent-index file, `e2fsck`/`dumpe2fs`/`debugfs`/mount oracle,
  round-trip of a real `mke2fs -O metadata_csum,64bit` image, and ext2/ext3
  legacy layout.
- `NyaFsTests/Ext4DefaultProfileTests.cs` — 8 tests: the exact mke2fs feature
  string and `s_flags`; resize_inode (inode 7, reserved GDT count) and
  orphan_file (inode 12, size/blocks, zeroed tails); flex_bg packing and
  sparse_super backup locations (`dumpe2fs -g`); 8/48/144/256 MiB structural
  sweeps; `e2fsck -fn` + mount ro/rw + SHA-256; round-trip of a real
  `mke2fs -t ext4` (1.47.2 defaults) image; linear 300-entry directory and a
  multi-MB file. Fixture: `Fixtures/ext4/ext4-default.img.gz`.
- `NyaFsTests/Ext4HtreeTests.cs` — 7 tests: an independent crc32c/HALF_MD4/dx
  layout verifier; 0/1/2/10/100/500-entry directories (linear → indexed,
  including the single-leaf boundary), 5000 entries (root only) and 20000
  entries (`dx_node` level), long/UTF-8/255-byte names, inline_data interop,
  the WSL oracle, and reading a kernel-built fixture then load→store→read
  (SHA-256). Fixture: `Fixtures/ext4/ext4-htree.img.gz` (32 MiB, `/big` with
  1500 files, `/utf8`).
- `NyaFsTests/ExtWriterTests.cs` — UTF-8 names on ext2/ext3/ext4 (Cyrillic
  directory and file name, byte length != char length) and device major/minor
  round-trip (`1:3`, `8:1`).
- `NyaFsTests/SparseFilesTests.cs` — sparse/unwritten ranges: ext4 Hole +
  Unwritten round-trip, plugin import/rewrite, `auto`/`true`/`false` policy
  (dense, generated zero-block holes, all-hole file), ext2/ext3 classic block
  map holes, XFS Hole + Unwritten round-trip and policy, and reading ranges
  from the real `xfs_v5_sample` fixture. Oracle: `e2fsck -fn` clean on the
  sparse/unwritten ext4 image and `xfs_repair -n` clean on the sparse/unwritten
  XFS image.
- `NyaFsTests/Ext4InlineDataTests.cs` — 7 tests: option off keeps the classic
  layout; files 0/1/60/61/100/127/128 inline vs 129/4096 extents; directories
  (empty, 1, 4, 5, 9, 20 entries); inline + xattr/hardlink/timestamps; reading
  a real kernel fixture (`Fixtures/ext4/ext4-inline.img.gz`, 32 MiB); UTF-8 and
  long names; option through layout/script. Oracle: `mke2fs -O
  inline_data,metadata_csum,64bit`, `e2fsck -fn` clean, `dumpe2fs -h`,
  `debugfs -R 'stat'` (`Flags: 0x10000000`, `Blockcount: 0`, `Size of inline
  data`), mount ro + SHA-256, and a kernel rw write inside an inline directory
  followed by another clean `e2fsck`.
- Oracle (WSL, e2fsprogs 1.47.2, kernel 6.18): `e2fsck -fn` clean,
  `dumpe2fs -h`/`tune2fs -l` show `Inode size: 256`, `metadata_csum`, `64bit`,
  checksum type/seed; `debugfs -R 'stat /file'` shows crtime/extra inode
  fields/inode checksum; mount ro and SHA-256 of all files match; real
  `mke2fs -t ext4 -b 1024 -O metadata_csum,64bit` image (3 groups, flex_bg,
  131 files) loads/stores cleanly. Fixture:
  `NyaFsTests/Fixtures/ext4/ext4-modern.img.gz`.
- Default-profile oracle: `dumpe2fs -g` is **byte-identical** to `mke2fs` at
  8, 16, 24, 40, 48, 96, 136, 144, 256 MiB and 2 GiB; `debugfs -R 'stat <7>'`
  (resize inode) and `'stat <12>'` (orphan file, 32 blocks) match mke2fs'
  sizes/block counts; `e2fsck -fn` clean for 2 MiB–2 GiB, mount ro + SHA-256,
  rw create/delete + repeated `e2fsck` clean. Independent CLI image (48 MiB
  request, 300 files, 30 MB file, Cyrillic): features exactly the mke2fs list,
  `signed_directory_hash`, `Reserved GDT blocks: 256`, `Orphan file inode: 12`,
  sparse groups 2/4 without superblocks, 303 files readable.
- htree oracle: `debugfs -R 'htree /big'` matches the kernel layout (hash
  version 1, info length 8, count/limit, ascending hashes, checksum); a
  5000-entry directory is root-only (count 96/limit 123), 20000 entries use one
  `dx_node` level (root count 4); `e2fsck -fn` clean, mount ro looks up every
  name, rw create/delete followed by `e2fsck -fn` clean; `e2fsck -fyD`
  rebalances leaves (valid) and leaves the image clean. Independent CLI image:
  `/many` with 300 files has `Flags: 0x81000`, `Size: 7168`, a 6-leaf `dx_root`
  (limit 123), `e2fsck -fn` clean, mount ro sees 300 files, hash half_md4.
- Checksum conventions were cross-checked against mke2fs output before trusting
  e2fsck (sb `crc32c(~0, sb[0..0x3FC])`, GDT `seed→group→desc`, inode
  `seed→ino→gen→inode`, dir `seed→ino→gen→block[0..bs-12]`, extent tail at
  `12+eh_max*12`, xattr `seed→block_LE64→block`).
- `NyaFsTests/ExtChecksumTests.cs` — 14 tests: mke2fs fixtures (`ext4-modern`,
  `ext4-default`, `ext4-htree`, `ext4-inline`) verify clean; synthetic clean
  ext2/ext3/ext4; corruption of superblock, group descriptor, block/inode
  bitmaps, inode checksum (lazy read + full scan), linear directory block,
  htree `dx_root`/leaf, xattr block and extent-tree block (read + full scan).
- `NyaFsTests/ExtJournalTests.cs` — 7 tests: clean ext4 journal is left alone;
  CSUM_V3 + 64-bit journal replays multiple tags with UUID/`SAME_UUID` and an
  escaped data block without changing the source image; legacy no-checksum
  journal with revoke-before-later-write semantics and an uncommitted tail;
  uncommitted-only journal replays nothing; replay can replace the filesystem
  superblock before it is opened; ext3 classic block-map journal replay;
  corrupted journal superblock/descriptor/data checksums report
  `JournalError` + `IsComplete=false` and keep the old data.

## Limitations

- `inline_data` capacity is 128 bytes (60 `i_block` + 68 xattr with a 256-byte
  inode, `i_extra_isize = 32`); the root directory is never inline; user xattrs
  always use the external block, so the inline capacity is not reduced;
  `ea_inode` is not supported.
- No `bigalloc`, fscrypt, fsverity, casefold or project quotas.
- htree writing supports at most two levels (`indirect_levels` 0/1); deeper
  trees (which require `large_dir`) are rejected. The writer emits only
  HALF_MD4 (`s_def_hash_version = 1`) with an all-zero hash seed (valid; the
  kernel uses the MD4 default state), reads legacy/TEA too; the leaf
  distribution is valid but not byte-identical to `e2fsck -D` (which may
  rebalance and exit 1).
- The journal is fixed at 1 MiB (1024 blocks) and no `lost+found` is created;
  `s_r_blocks_count` is the shared ext2 constant (5% clamped), so the data-area
  placement can differ from mke2fs while the group descriptors are identical.
- Metadata checksums can be verified on demand (`VerifyMetadataChecksums`)
  and lazily on the read paths; orphan-file blocks and backup superblocks are
  not checked. JBD2 replay covers internal journals (v1/v2, legacy/CSUM_V3,
  revoke/escape); journal checksum v2, fast commits and external journals are
  not replayed; backup superblocks are not used if the primary is unreadable.
  htree index nodes are enumerated, not searched by hash; xattrs are stored in
  one external block.
- 64-bit high halves are written as zero; the in-memory writer is limited to
  < 2 GiB and the streaming writer handles ≥ 2 GiB; volumes below ~1.2 MiB are
  rejected.
- Sparse/unwritten ranges are block-granular (whole blocks only, including a
  zero-filled final partial block as a hole); partial-block holes and
  `fallocate` preallocation semantics beyond Hole/Unwritten are not modeled.
  `ext2`/`ext3` have no unwritten flag and write Unwritten as Hole;
  `inline_data` files always stay dense. `ext4.sparse-files` defaults to
  `auto` (preserve source ranges); `true` generates holes from all-zero blocks
  only when the input has no sparse ranges, `false` forces dense output.
