# NILFS2

NILFS2 is the New Implementation of a Log-structured File System, the
Linux log-structured filesystem (on-disk revision 2.0). NyaFs reads and
writes clean NILFS2 volumes with the `fs.nilfs2` plugin (`nilfs2`, aliases
`nilfs-2`, `linux-nilfs2`; format `nilfs2`). The `nilfs` alias is
deliberately reserved for the original NILFS version 1.

Code: `Plugins/NyaFsAncientFs/Nilfs2Format.cs`, `Nilfs2Reader.cs`,
`Nilfs2Writer.cs`, `Nilfs2FilesystemPlugin.cs`.

## On-disk layout

All integers are little-endian; block size `B = 1 << (s_log_block_size + 10)`
(1024..65536, power of two; writer supports 1024/2048/4096). CRC is the
raw Linux `crc32_le()` (reflected polynomial `0xEDB88320`, no pre/post
inversion) seeded with `s_crc_seed`.

- **Superblocks**: primary at byte offset 1024, secondary at
  `((device_size >> 12) - 1) << 12` (`device_size - 4096` on a 4 KiB-aligned
  volume). Each record is 1024 bytes, of which `s_bytes` (normally 0x118)
  bytes are covered by `s_sum = crc32_le(s_crc_seed, sb[0..s_bytes))` with
  the `s_sum` field itself zeroed.
  - Header: `s_rev_level u32 @0 = 2`, `s_minor_rev_level u16 @4`,
    `s_magic u16 @6 = 0x3434`, `s_bytes u16 @8`, `s_flags u16 @10`,
    `s_crc_seed u32 @12`, `s_sum u32 @16`, `s_log_block_size u32 @20`,
    `s_nsegments u64 @24`, `s_dev_size u64 @32`, `s_first_data_block u64 @40`,
    `s_blocks_per_segment u32 @48` (power of two >= 16),
    `s_r_segments_percentage u32 @52`, `s_last_cno u64 @56`,
    `s_last_pseg u64 @64`, `s_last_seq u64 @72`, `s_free_blocks_count u64 @80`,
    times at 88/96/104, mount/state/error fields at 112..121,
    `s_checkinterval @128`, `s_creator_os @132`, `s_first_ino u32 @140 = 11`,
    entry sizes `s_inode_size @144 = 128`, `s_dat_entry_size @146 = 32`,
    `s_checkpoint_size @148 = 192`, `s_segment_usage_size @150 = 16`,
    `s_uuid[16] @0x98`, `s_volume_name[80] @0xA8`,
    `s_feature_compat/compat_ro/incompat u64 @0x100/0x108/0x110`.
  - Segment 0 starts at `s_first_data_block = ceil(4096 / B)` (1 for a
    4096-byte block); segment `n > 0` spans `[n*bps, n*bps + bps)`.
- **Segment summaries**: each partial segment starts with a 64-byte
  `nilfs_segment_summary` followed by packed `nilfs_finfo` (24 bytes:
  `fi_ino u64, fi_cno u64, fi_nblocks u32, fi_ndatablk u32`) and
  `nilfs_binfo` entries:
  - regular files/directories: data block -> 16-byte `binfo_v`
    (`bi_vblocknr u64, bi_blkoff u64`); B-tree node block -> 8-byte
    virtual block number;
  - DAT inode 3: data block -> 8-byte `bi_blkoff`; B-tree node block ->
    16-byte `binfo_dat` (`bi_blkoff u64, bi_level u8, pad[7]`).
  Items are packed sequentially; an item that would cross a block boundary
  moves to the next summary block. Summary fields: `ss_datasum @0`,
  `ss_sumsum @4`, `ss_magic @8 = 0x1EAFFA11`, `ss_bytes @12 = 64`,
  `ss_flags @14` (`LOGBGN=1`, `LOGEND=2`, `SR=4`), `ss_seq u64 @16`,
  `ss_create u64 @24`, `ss_next u64 @32` (next segment start block),
  `ss_nblocks u32 @40`, `ss_nfinfo u32 @44`, `ss_sumbytes u32 @48`,
  `ss_cno u64 @56`. `ss_sumsum` covers `[8, ss_sumbytes)`;
  `ss_datasum` covers the whole partial segment `[4, ss_nblocks * B)`.
- **Super root**: the last block of the final partial segment when `SR` is
  set: `sr_sum u32 @0` (crc32 over `[4, sr_bytes)`), `sr_bytes u16 @4 = 400`,
  `sr_flags u16 @6`, `sr_nongc_ctime u64 @8`, then the 128-byte inodes of
  DAT (ino 3), cpfile (ino 4), sufile (ino 5) at offsets 16/144/272.
- **Inode** (128 bytes): `i_blocks u64 @0`, `i_size u64 @8`,
  `i_ctime u64 @16`, `i_mtime u64 @24`, `i_ctime_nsec u32 @32`,
  `i_mtime_nsec u32 @36`, `i_uid u32 @40`, `i_gid u32 @44`,
  `i_mode u16 @48`, `i_links_count u16 @50`, `i_flags u32 @52`,
  `i_bmap[7] u64 @56` (56 bytes), `i_xattr u64 @112`, `i_generation @120`,
  `i_pad @124`. For char/block devices the first bmap word is
  `i_device_code` (`huge_decode_dev` = Linux `new_decode_dev`, 12-bit
  major, 20-bit minor).
- **Block maps**: if `i_bmap[0] & 1 == 0` the map is direct: six pointers at
  `i_bmap[1..6]` for logical keys 0..5. Otherwise it is a B-tree: the root
  node is embedded in the 56-byte bmap area (`bn_flags @0 = 1`,
  `bn_level @1`, `bn_nchildren u16 @2`, pad @4..7, 3 keys @8..31, 3
  pointers @32..55); non-root nodes are single `B`-byte blocks with
  `bn_flags=0, bn_level, bn_nchildren`, 8-byte extra pad, keys at offset 16
  and pointers at `16 + ncmax * 8` where `ncmax = (B - 16) / 16` (255 for
  4096). Keys are the first logical block key of each child subtree.
  DAT inode 3 uses physical block numbers; every other inode
  (ifile/cpfile/sufile and all user files) uses virtual block numbers
  translated through DAT.
- **DAT** (`ino 3`): persistent-allocator metadata file. Group 0 starts
  with a descriptor block (an array of `pg_nfrees u32`, initially
  `B * 8` entries per group) and a bitmap block (LSB-first, bit 0 reserved
  for vblock 0), followed by entry blocks containing 32-byte
  `nilfs_dat_entry` records (`de_blocknr @0`, `de_start @8`, `de_end @16`,
  `de_rsv @24`); a live mapping has `de_start <= cno < de_end`
  (`de_end = ~0ULL` for current entries). Group layout generalizes by
  `entries_per_group = B*8`, `entries_per_block = B/entry_size`, one bitmap
  block + entry blocks per group, plus descriptor blocks every `B/4` groups.
- **ifile** (`ino 6`): same palloc layout with 128-byte `nilfs_inode`
  entries; its inode is stored in the checkpoint (`cp_ifile_inode`).
- **cpfile** (`ino 4`): header (`ch_ncheckpoints u64, ch_nsnapshots u64,
  snapshot_list 16 bytes`), then 192-byte `nilfs_checkpoint` entries
  starting at entry index `cno + first_offset - 1` (`first_offset = 1`):
  flags @0 (bit 1 = INVALID), snapshot list @8, `cp_cno @24`,
  `cp_create @32`, `cp_nblk_inc @40`, `cp_inodes_count @48`,
  `cp_blocks_count @56`, `cp_ifile_inode @64`.
- **sufile** (`ino 5`): 24-byte header (`sh_ncleansegs, sh_ndirtysegs,
  sh_last_alloc`), 16-byte `nilfs_segment_usage` entries starting at index
  `segnum + 2` (`su_lastmod u64, su_nblocks u32, su_flags u32`;
  bits 0/1 = ACTIVE/DIRTY). Segments beyond the written file can be
  sparse (treated as clean).
- **Directories**: ext2-style records in file data blocks:
  `inode u64, rec_len u16 (0xFFFF = 65536), name_len u8, file_type u8,
  name[]`; record lengths are 8-byte aligned; `.` and `..` lead the first
  block; file types 1/2/3/4/5/6/7 = regular/dir/char/block/FIFO/socket/
  symlink. Directories use normal file blocks/B-tree maps. Symlinks store
  the UTF-8 target bytes as file data; char/block devices store encoded
  dev_t in `i_device_code`; FIFO/socket use their mode type.

## Reader

`Nilfs2Reader`:

- validates both superblock copies (`s_magic`, revision, geometry, raw CRC)
  and chooses the one with the newer `s_last_cno` (falling back to the
  secondary if the primary is corrupt);
- reads and verifies the partial segment pointed to by `s_last_pseg` /
  `s_last_seq` (summary checksum, data checksum, super-root checksum);
- if that partial segment/super-root is unusable, scans every segment's
  partial-segment summaries for a valid super root, chooses the newest
  `(ss_cno, ss_seq)` and marks the result incomplete. It does not replay
  dirty logs or mount snapshots; a volume marked not-clean is reported via
  `IsValidState = false`;
- translates virtual blocks through DAT entries with lifetime checks;
- reads cpfile/ifile/sufile metadata, direct and B-tree inode maps,
  directories, files, symlinks, character/block devices, FIFO and socket
  entries with UID/GID/mode, `ctime`/`mtime` (seconds + nanoseconds), hardlink
  identities (`InodeId = ino`, `LinkCount = i_links_count`); reports root
  owner/mode and directory identities `nilfs2:<ino>`;
- skips `.`/`..`, guards directory cycles/depth and duplicate names,
  reports unsupported/corrupt structures, bad checksums and truncated
  images as `IsComplete = false` (bad superblocks/super-root raise
  `InvalidOperationException`); image bytes must fit in a `byte[]`.

Limitations: no log roll-forward/dirty recovery, no snapshot selection, no
xattr/ACL exposure, no encryption/compression in NILFS2. Block sizes 1024
through 65536 are accepted by the reader; block groups beyond the first are
supported by the general palloc formulas.

## Writer

`Nilfs2Writer` creates a fresh, clean NILFS2 volume with a single checkpoint
(`cno = 1`) written as one logical segment across one or more full segments:

- Options (prefix `nilfs2`):
  - `block-size`: 1024, 2048 or 4096 (default 4096);
  - `blocks-per-segment`: power of two 16..65536; `0` = automatic;
  - `label`: UTF-8 volume label up to 80 bytes;
  - `uuid`: 32 hex digits, optional hyphens; empty = random.
- `FsSize` must be a multiple of 4096 (and therefore of the block size) and
  at least 16 segments; `0` selects an automatic size from the payload and
  block/segment geometry. At least one reserved/next segment must exist
  after the last written segment. Images > 2 GiB are rejected.
- The writer builds in-memory plans for every inode, assigns virtual block
  numbers for all non-DAT blocks (including metadata files), builds padded
  directories, direct maps (<= 6 data blocks) or balanced B-trees with an
  embedded 3-entry root, lays out payload blocks across partial segments
  (`LOGBGN` on the first, `LOGEND|SR` on the last, `LOGBGN|LOGEND|SR` for a
  single partial segment), fills segment summaries (finfo/binfo packing),
  super-root, checkpoint, ifile, sufile, DAT palloc metadata, CRCs and both
  superblock copies. Segment 0 starts at `ceil(4096/B)`; the sufile marks
  written segments and one reserved next segment active/dirty.
- Supports regular files, directories, symlinks, char/block devices, FIFO,
  socket, UID/GID/mode, ctime/mtime, UTF-8 names up to 255 bytes, and
  hardlinks (aliases share one inode/data with the computed link count).
  Rejects xattrs, empty/oversized (>512 KiB) symlink targets, invalid
  names (empty, `.`, `..`, NUL, `/`, >255 bytes), duplicate siblings,
  depth >64, invalid options/UUID/label, misaligned/too-small sizes.
- File blocks are stored uncompressed; the writer has no journal replay or
  background cleaner (a single clean checkpoint is enough for mounting and
  normal read-only inspection; subsequent kernel writes would allocate/clean
  segments normally).

## Validation and fixtures

- Real `mkfs.nilfs2` (nilfs-utils 2.2.11) fixtures:
  `NyaFsTests/Fixtures/nilfs2/nilfs2-mkfs.img.gz` (4096-byte blocks,
  16 MiB, 63 segments, label `TESTVOL`) and
  `nilfs2-mkfs-1k.img.gz` (1024-byte blocks, 16 MiB, 255 segments, label
  `NILFS1K`), both empty root volumes.
- Independent Python builder/checker `tools/checkers/nilfs2/nilfs2_tool.py`:
  - `gen <out.img[.gz]>` builds the deterministic 8 MiB fixture
    `nilfs2-sample.img.gz` (`NILFS2FIX`, 4096-byte blocks, 32 blocks per
    segment, 63 segments): 3.5 MB multi-level B-tree file, 300 KB file,
    7-block direct-boundary file, nested/80-entry directories, symlink,
    char 1:3, block 8:1, FIFO, socket, UTF-8 name and hardlinks;
  - `check <image[.gz]>` validates superblocks, segment summaries/CRCs,
    super-root, DAT lifetimes/palloc, checkpoint/ifile/sufile, direct and
    B-tree maps, directory layout, link counts and the complete tree.
- Official `nilfs-tune -l` reads the superblock and geometry of every fixture
  and C# writer output; `dumpseg <dev> <segnum>...` parses our segment
  summaries, finfos/binfos, virtual-to-physical DAT translations and DAT
  B-tree node records. The WSL kernel lacks the `nilfs2` module and
  `nilfs-utils` has no userspace `fsck`, so kernel mount checks were not
  possible in this environment; the Python checker plus `dumpseg`/`nilfs-tune`
  provide the structural oracle.
- Writer outputs validated with the Python checker and `nilfs-tune`/`dumpseg`:
  8 MiB at 1024/2048/4096-byte blocks and 16 MiB with a 4.1 MB level-3
  B-tree file.
- Tests: `NyaFsTests/Nilfs2Tests.cs` covers real mkfs fixtures, the
  independent fixture, writer round-trips at all block sizes, automatic and
  empty volumes, level-3 B-tree files, invalid input rejection, corrupt
  superblock/log/root handling, secondary-superblock fallback and the image
  pipeline.
