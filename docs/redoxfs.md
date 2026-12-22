# RedoxFS

RedoxFS is the default copy-on-write filesystem of Redox OS (Rust
microkernel OS). NyaFs reads and writes on-disk version 8 images with the
`fs.redoxfs` plugin (`redoxfs`, aliases `redox`, `redox-os`, `redoxos`,
`rfs`; format `redoxfs`).

Code: `Plugins/NyaFsAncientFs/RedoxFsFormat.cs`, `RedoxFsReader.cs`,
`RedoxFsWriter.cs`, `RedoxFsFilesystemPlugin.cs`.

## On-disk layout

All integers are little-endian; the filesystem block is fixed at 4096 bytes.
The image may start with a reserved bootloader prefix; header and block
numbers are relative to the start of the filesystem (`fs.block`).

- **Header ring**: 256 blocks starting at the filesystem base. A header is
  4096 bytes: signature `RedoxFS\0`, version `u64 = 8` at 0x08, UUID at 0x10,
  `size` in bytes at 0x20, `generation` at 0x28, `tree` pointer at 0x30,
  `alloc` pointer at 0x40, 64 key slots at 0x50 (3072 bytes), `release`
  pointer at 0xC50, padding, encrypted hash at 0xFE8, and `hash` at 0xFF8.
  `hash = SeaHash(bytes[0..0xFF8])` (SeaHash with the standard constants,
  `hash = diffuse(a ^ b ^ c ^ d ^ len)`). The header slot is
  `generation % 256`. For unencrypted volumes bytes 0xFE8..0xFEF hold the
  little-endian hash and 0xFF0..0xFF7 are zero. The reader scans blocks
  0..65535 for a valid header, derives the ring base from
  `slot = generation % 256`, and chooses the highest generation in the ring.
- **Block pointers**: 16 bytes `(addr u64, hash u64)`. `addr` encodes
  `index = addr >> 8`, `level = addr & 0xF` (a level-n block occupies
  `1 << n` consecutive level-0 blocks = `4096 << n` bytes) and optional
  `decomp_level = (addr >> 4) & 0xF`. Null pointers have index 0. Marker
  pointers have `(addr | 0xF) == u64::MAX` and `hash == u64::MAX`; the marker
  level is `addr & 0xF`. Non-null pointers hash the full pointed data with
  SeaHash; tree/list/node pointers use level 0.
- **Object tree**: header `tree` points to a four-level `TreeList` (level 3,
  then 2, 1, 0). Each `TreeList` block contains 254 `BlockPtr` entries
  (16 bytes each, 4064 bytes) and 32 bytes of full flags (`[u128; 2]`,
  little-endian; bit i = branch i full; only bits 0..253 are used). At level 0
  entries point to 4096-byte `Node` blocks; higher levels point to the next
  `TreeList`. A 4-byte `TreePtr` encodes `(i3,i2,i1,i0)` as
  `id = i3<<24 | i2<<16 | i1<<8 | i0`; slot 0 of the first level-0 block is
  reserved (id 0), root is id 1. Full flags at level 0 mark occupied slots
  (including the reserved slot 0); flags at higher levels equal the child's
  `tree_list_is_full`.
- **Node** (4096 bytes): `mode u16` (type 0x8000 file / 0x4000 dir /
  0xA000 symlink / 0xC000 socket, low 12 bits permissions), `uid u32` at 0x02,
  `gid u32` at 0x06, `links u32` at 0x0A, `size u64` at 0x0E, `blocks u64` at
  0x16, `ctime/ctime_nsec` at 0x1E/0x26, `mtime/mtime_nsec` at 0x2A/0x32,
  `atime/atime_nsec` at 0x36/0x3E, `record_level u32` at 0x42, `flags u32` at
  0x46 (bit 0 = inline data), 54 bytes padding to 0x80, then 3968 bytes of
  `level_data` at 0x80.
  - For files/symlinks with inline data (size < 3968), `level_data` is raw
    content; `record_level` is 5 for files and 0 for symlinks.
  - Otherwise files/symlinks store records of `4096 << record_level` bytes.
    `NodeLevelData` is a block-pointer table: 128 pointers at 0x80 (records
    0..127), 64 pointers at 0x880 (level-1 tables), 32 at 0xC80, 16 at 0xE80
    and 8 at 0xF80. Each table block is a 4096-byte `BlockList` with 256
    pointers. Records can be null (sparse zeros), compressed (first 2 bytes
    little-endian compressed length, raw LZ4 block decompressing to
    `4096 << decomp_level`), or uncompressed. Pointer hash covers the full
    allocated block span.
  - Directories use `level_data`: `level0[0]` is a marker whose level is the
    H-tree height (0 = single DirList), `level0[1]` points to the DirList
    (`level == 0`) or root HTreeNode (`level > 0`). Empty directories have
    zero level data and size 0. Directory node `size` = number of directory
    storage blocks × 4096; `blocks` = 1 + storage blocks.
  - **DirList** layout as written by current Rust RedoxFS: 4092 bytes of
    serialized entries at offset 0, `count u16` at 4092, `entry_bytes_len u16`
    at 4094. Each entry is `node_tree_ptr u32` + `name_len u8` + UTF-8 name
    (1..252 bytes). The source `DirList` has no `#[repr(C)]`; the current
    compiler places `entry_bytes` first, then count/len (verified against
    official `redoxfs-ar` images).
  - **HTreeNode** (`#[repr(C, packed)]`): 204 entries of 20 bytes:
    `htree_hash u32` (maximum `seahash(name) as u32` in the subtree, with
    `u32::MAX` mapped to `u32::MAX-1`), `ptr` (16 bytes). Unused entries are
    `hash=u32::MAX`, null pointer. Used entries are sorted by hash; a
    DirList leaf covers names whose hashes fit the leaf range. Reader walks
    all non-null entries recursively; writer balances leaves/levels.
- **Allocation log**: header `alloc` points to the newest `AllocList` block;
  each has `prev` block pointer at 0 and 255 `AllocEntry` records
  (`index u64`, `count i64`). Positive count = free range, negative = used
  range. Replaying entries from the oldest block to the newest reconstructs
  the allocator free set (positive deallocates, negative allocates exact
  blocks). A clean freshly built volume can be represented by one positive
  free range.
- **Release list**: header `release` points to a chain of `ReleaseList`
  blocks (nodes pending release). The reader ignores a non-empty list;
  the writer emits a null pointer.

## Reader

`RedoxFsReader` supports raw images with or without a reserved bootloader
prefix, finds the highest valid header generation, verifies SeaHash checksums
of every metadata and data block it reads, traverses the four-level object
tree, reads H-tree directories, inline and record-based files/symlinks,
LZ4-compressed records (raw block `lz4_flex` stream), sparse/null records,
UID/GID/mode, Unix timestamps (seconds + nanoseconds), and hardlink
identity (`InodeId = TreeId`, `LinkCount = node.links`). Directory identities
are `redoxfs:<TreeId>`. Directories do not expose `.`/`..` entries (FUSE adds
them synthetically). Damaged directories are skipped and damaged files return
partial/empty data with `IsComplete = false`; bad headers/root tree throw
`InvalidOperationException` at construction. Sockets/unknown node types are
not representable in the universal tree and mark the image incomplete.

Limits: file reads return `byte[]` up to `Int32.MaxValue`; encrypted volumes
are not decrypted (detection requires an unencrypted header); writer output
is uncompressed (reader supports LZ4); there is no journal/release-list
replay because clean snapshots are expected.

## Writer

The writer builds a fresh version-8 volume (no bootloader prefix, filesystem
base block 0):

- Options (prefix `redoxfs`):
  - `blocks` — volume size in 4096-byte blocks when `FsSize` is not set
    (`0` = automatic).
  - `uuid` — volume UUID as 32 hex digits (hyphens optional); empty =
    random UUID via `Guid.NewGuid()`.
- `FsSize` must be a multiple of 4096 bytes. Automatic sizing starts at
  4 MiB (1024 blocks) and grows in 4 MiB steps until the tree fits. At least
  one free block is required. Images over 2 GiB are rejected (in-memory
  `byte[]`).
- Layout: fixed blocks 257 (tree L3), 258 (alloc log), 259 (root node), 260
  (tree L2), 261 (tree L1); dynamic blocks start at 262. Header copies are
  written at block 0 (generation 0) and block 1 (generation 1). Tree level-0
  blocks are allocated per 256-id group, allowing more than 253 nodes. The
  allocation log is one positive free range `[used_end, total_blocks)`.
- Files < 3968 bytes and symlinks < 3968 bytes are inline; larger files use
  record level 5 (128 KiB records) and symlinks record level 0 (4 KiB),
  splitting each record into the smallest power-of-two block level covering
  the written chunk, padding records with zeros. Record indices 0..127 live
  in the node; indices 128+ use allocated level-1 `BlockList` tables (writer
  supports up to 64 such tables; in-memory image limit caps file size).
- Directories: empty dirs have zero level data; entries fitting one DirList
  use marker level 0; larger directories are split into hash-sorted DirList
  leaves and balanced HTreeNode levels (supporting level 2+ trees).
- Names: UTF-8, 1..252 bytes, no NUL, `/` or `:`, no `.`/`..`, unique
  case-sensitive names. Rejects devices/FIFO/socket, duplicate names,
  invalid options/UUID, misaligned/too-small sizes, empty symlink targets
  and targets over 512 KiB.
- Hardlinks: repeated `HardlinkId` file items reuse one inode/TreePtr and
  increment `links`; the first name's content is authoritative. Metadata,
  timestamps and permissions are written to the node block; directories are
  exempt from hardlink identity. Writer does not compress records or create
  sparse holes.

## Validation

- Independent Python tool `tools/checkers/redoxfs/redoxfs_tool.py`:
  - `gen <out.img[.gz]>` builds the 4 MiB fixture (`redoxfs-sample.img.gz`)
    from an independent builder.
  - `check <image[.gz]>` validates header hash/signature/version, header ring
    selection, SeaHash of tree/index/node/directory/record blocks, tree full
    flags, H-tree hashes/ordering, DirList layout, node block accounting,
    record chains and LZ4 decompression, allocation-log replay, free/used
    consistency and reachable-node/link counts.
- Fixtures:
  - `NyaFsTests/Fixtures/redoxfs/redoxfs-sample.img.gz` — 4 MiB / 1024
    blocks, UUID `00112233-4455-6677-8899-aabbccddeeff`, 11 root entries,
    inline/record boundary files, 300000-byte multi-record file, UTF-8 name,
    symlink, nested dirs, 80-long-name HTree split directory, hardlink pair.
  - `NyaFsTests/Fixtures/redoxfs/redoxfs-real.img.gz` — 4 MiB official
    `redoxfs-ar` image (RedoxFS 0.9.1 built from source), with LZ4-compressed
    large records, HTree-split `longdir` (80 long names), symlink and UTF-8
    name.
- Official oracle validation: `redoxfs-ar` generated the real fixture;
  `redoxfs-clone` (official crate) opened and cloned:
  - the C# writer output for the full tree (4 MiB, inline/records, HTree
    longdir, hardlinks, symlink);
  - the independent Python generator fixture;
  - the C# writer output for a 16,777,217-byte file using the level-1 record
    table (128 compressed records on clone), cloned to 32 MiB.
  Both original and cloned images pass `redoxfs_tool.py check`. Official
  `redoxfs` 0.9.1 sources were used as format reference
  (`F:\NYAFS\temp\redox\redoxfs`, compiled in WSL with cargo 1.99).
- Tests: `NyaFsTests/RedoxFsTests.cs` (8 tests: independent fixture details,
  official real fixture with LZ4+H-tree, full writer roundtrip including
  hardlinks/HTree, large-file level-1 table, options/auto/explicit/empty/
  case-sensitive names, invalid input, header fallback/damage, pipeline).
