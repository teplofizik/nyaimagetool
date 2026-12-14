# ext2 / ext3 / ext4

ext2, ext3 and ext4 are read and written (`fs.ext2`, `fs.ext3`, `fs.ext4`).
ext2/ext3 keep their legacy layout; **ext4 writes a modern 256-byte-inode
filesystem with extents, 64-bit descriptors and metadata checksums**.

## Writer

- **ext2**: 128-byte inodes, 32-byte group descriptors, block maps (direct +
  indirect).
- **ext3**: ext2 layout plus an empty JBD2 journal (inode 8).
- **ext4**:
  - 256-byte inodes (`s_inode_size = 256`, `s_min/want_extra_isize = 32`,
    `i_extra_isize`, `i_crtime`/nsec);
  - features: `has_journal filetype extent 64bit metadata_csum_seed extra_isize
    metadata_csum`; `inline_data` is added only with the `ext4.inline-data`
    option;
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
  - device nodes use the kernel `old_encode_dev` encoding
    (`(major << 8) | minor`, major ≤ 0xFFF, minor ≤ 0xFF), fixed in 1.23.1.
- Ext2/ext3 byte layout is preserved (no checksum/64bit features, 32-byte
  descriptors, zero dirent type bytes).

## Reader

- Parses ext2/ext3/ext4, 128/256-byte inodes, 32/64-byte group descriptors,
  64-bit block numbers, extents and block maps, inline and external xattrs.
- Reads `inline_data` files and directories in both the `i_block` and
  `system.data` forms; `system.data` is never exposed as a user xattr.
- Directory content is walked block-by-block so the `metadata_csum` dirent
  tail is not treated as a terminator.
- Metadata checksums are parsed but not verified; indexed (htree) directories
  are read as linear leaf blocks (internal dx nodes are not traversed as an
  index).

## Verification

- `NyaFsTests/Ext4FeatureTests.cs` — 6 tests: modern feature bits, checksums
  for directories/extents/xattrs, multi-block group descriptors, a 300-entry
  directory + 30 MiB file with extent index, `e2fsck`/`dumpe2fs`/`debugfs`/
  mount oracle, round-trip of a real `mke2fs -O metadata_csum,64bit` image,
  and ext2/ext3 legacy layout.
- `NyaFsTests/ExtWriterTests.cs` — UTF-8 names on ext2/ext3/ext4 (Cyrillic
  directory and file name, byte length != char length) and device major/minor
  round-trip (`1:3`, `8:1`).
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
- Checksum conventions were cross-checked against mke2fs output before trusting
  e2fsck (sb `crc32c(~0, sb[0..0x3FC])`, GDT `seed→group→desc`, inode
  `seed→ino→gen→inode`, dir `seed→ino→gen→block[0..bs-12]`, extent tail at
  `12+eh_max*12`, xattr `seed→block_LE64→block`).

## Limitations

- `inline_data` capacity is 128 bytes (60 `i_block` + 68 xattr with a 256-byte
  inode, `i_extra_isize = 32`); the root directory is never inline; user xattrs
  always use the external block, so the inline capacity is not reduced;
  `ea_inode` is not supported.
- No `bigalloc`, fscrypt, fsverity, casefold or project quotas.
- The writer does not build `flex_bg`, `resize_inode`, `dir_index` (htree),
  `orphan_file`, `sparse_super`, `huge_file`, `dir_nlink` or `large_file`; the
  emitted feature set is the subset above.
- Metadata checksums are not verified by the reader; htree index nodes are not
  walked as an index; xattrs are stored in one external block.
- 64-bit high halves are written as zero (images fit a `byte[]`); ext4 writer
  images must be ≥ 8 MiB and < 2 GiB.
- No sparse file creation.
