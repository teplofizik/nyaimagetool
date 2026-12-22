# DragonFly BSD HAMMER2 (`fs.hammer2`, read/write)

HAMMER2 is the modern copy-on-write, clustered, block-based filesystem of
DragonFly BSD (the successor of HAMMER1).  This plugin reads existing HAMMER2
volumes and writes fresh single-volume HAMMER2 filesystems.

- Plugin: `fs.hammer2` (format `hammer2`, aliases `hammer2`, `h2`,
  `dragonfly-hammer2`, `dfly-hammer2`, `dfly-h2`; extension `hammer2`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/Hammer2Format.cs`, `Hammer2Reader.cs`,
  `Hammer2Writer.cs`, `Hammer2FilesystemPlugin.cs`.
- Fixtures: `NyaFsTests/Fixtures/hammer2/`:
  - `hammer2-makefs.sparse.gz`, `hammer2-makefs-lz4.sparse.gz`,
    `hammer2-makefs-zlib.sparse.gz` — real images produced by
    `makefs -t hammer2` (kusumi/makefs, DragonFly makefs port), with
    compression `none`/`lz4`/`zlib`;
  - `hammer2-independent.sparse.gz` — independent Python builder output.
- Checker/builder: `tools/checkers/hammer2/hammer2_tool.py`.
- Tests: `NyaFsTests/Hammer2Tests.cs` (9 tests).

## Why a sparse fixture format?

HAMMER2 volumes are at least **8 GiB**: four volume-header zones, each 2 GiB
apart, plus reserved boot/aux areas and free space.  A test image is almost
entirely zeros (the real `makefs` fixtures above use only ~30–70 data pages).
The plugin's reader is therefore backed by `IRandomAccessStore` (via
`ImageData`) and never materializes the volume, and the fixtures use a simple
sparse container (`H2SP1` magic, logical size, compressed runs of 4 KiB
pages, optionally gzip-wrapped).  `hammer2_tool.py pack` converts a real raw
image (using `SEEK_DATA`/`SEEK_HOLE` on Linux) into this format, and `unpack`
materializes it again (as a sparse file on ext4/tmpfs) for `fsck_hammer2`.

## On-disk layout

- **Volume zones**: four 2 GiB zones.  Each starts with a 64 KiB volume header
  at offsets `0`, `2 GiB`, `4 GiB`, `6 GiB` (magic `0x48414d3205172011`,
  little-endian, version 2).  The best copy is the valid one with the highest
  `mirror_tid`.
- **Volume header** (`struct hammer2_volume_data`, 64 KiB):
  - `boot_beg/end` (0x400000..0x4400000 = 64 MiB boot area), `aux_beg/end`
    (0x4400000..0x14400000 = 256 MiB aux area), `volu_size`,
    `total_size`;
  - `fsid`, `fstype` UUID (`d19abb5c-2d86-dc11-a94d-01301bb8a9f5`);
  - `allocator_size/free/beg`, `mirror_tid`, `freemap_tid`, `bulkfree_tid`;
  - `sroot_blockset` at 0x200 (4 blockrefs) and `freemap_blockset` at
    0x800; `volu_loff[0]=0`, `volu_loff[1..63]=-1`;
  - checksums: CRC32C of bytes `0..507` at 0x1fc (`icrc_sects[7]`), CRC32C
    of sector 1 (`512..1023`) at 0x1f8 (`icrc_sects[6]`), CRC32C of bytes
    `0..65531` at 0xfffc.  The sector-0 CRC covers the sector-1 CRC slot, so
    sector 1 is finalized first.
- **Blockrefs** (`hammer2_blockref`, 128 bytes): type, methods (check<<4 |
  compression), copyid, keybits, vradix, flags, leaf_count, key,
  mirror/modify/update TIDs, `data_off` (offset with low 6 bits = radix, so
  physical size is `1 << radix`; minimum allocation 1 KiB), 16-byte embedded
  area (dirent head or stats) and 64-byte check area.  Types: inode 1,
  indirect 2, data 3, dirent 4, freemap node 5, leaf 6.
- **Inodes** (1024 bytes): version, object type, op_flags (`DIRECTDATA` 1,
  `PFSROOT` 2), mode, inode number, size, nlinks, iparent, name key/len,
  compression/check algo, UID/GID UUIDs (unix id = u32 at UUID offset 12),
  timestamps in microseconds since Unix epoch, 256-byte cached filename and
  a 512-byte union: embedded direct data for small files/symlinks, or four
  blockrefs for data blocks / directory entries.  Regular files up to 512
  bytes and symlinks <= 512 bytes are stored directly in the inode.
- **Directories** are not byte streams: their inode blockset contains hidden
  inode references (type INODE, key = inode number, keys below bit 63) and
  visible directory entries (type DIRENT, key = directory hash, bit 63 set).
  A dirent embeds `(inum, namlen, objtype)`.  Names <= 64 bytes live in the
  dirent's 64-byte check area (no hash); longer names (up to 255 bytes) use
  `data_off` pointing to a 1 KiB block holding the name and a real XXHASH64
  check.  Directory order is by 64-bit hash (HAMMER2 uses HAMMER1's field
  hash modified: `icrc32` over `. - _ ~`-separated parts + whole name,
  L16 bits, bit 63/15 forced).  The writer starts dirent keys at hash+1 and
  resolves collisions inside the 15-bit collision window.
- **Block sets / indirect trees**: each inode union and each indirect block
  holds 4/32 blockrefs; keys have a `key` and `keybits` range.  Indirect
  blocks are 4 KiB (32 refs) in the writer; larger sets are split by key bits
  (root split at bit 63, then recursively).
- **Data blocks**: logical file chunks are 64 KiB (`keybits=16`, key =
  logical offset).  Uncompressed blocks store the file bytes zero-padded to
  the next power-of-two size >= 1 KiB.  Compression is per blockref in
  `methods`: 0 none, 1 autozero, 2 LZ4 (4-byte little-endian compressed
  length followed by a raw LZ4 block), 3 zlib stream (zero-padded to the
  physical block).
- **Checks**: XXHASH64 with seed `0x4d617474446c6c6e` (default), CRC32C
  (`ISCSI32`), SHA192 (SHA-256 with 64-bit word 2 XOR word 3, first 24
  bytes), FREEMAP CRC32C, none/disabled.
- **Freemap**: 256 entries × 128 bytes per 32 KiB level-1 leaf; each entry
  covers 4 MiB with 512 bits of 2-bit-per-16 KiB state (`11` allocated,
  `00` free), `linear` offset and `avail` bytes.  The writer's allocations
  live in the first 1 GiB zone and are covered by one leaf at offset
  0x10000, referenced with keybits 30 and a FREEMAP check.
- **Super-root and PFS**: volume `sroot_blockset` points to the super-root
  inode (`SUPROOT`, PFS type 8).  Its blockset holds inode references
  (`flags PFSROOT`) to PFS roots (e.g. `LOCAL` and a user PFS such as
  `DATA`/`TREE`, pfs_type MASTER=6).  Mountable PFS roots have inode 1,
  `PFSROOT` op flag, a label as filename, and their blockset is the root
  directory.
- **Hardlinks** are multiple dirents with the same inode number; the inode
  is stored once (hidden inode reference under the first directory) with
  `nlinks` equal to the number of names.  Symlinks are inode type SOFTLINK
  (7) whose inode data is the UTF-8 target.  Devices/fifos/sockets use object
  types 5/6/4/9 with major/minor stored in the inode metadata.

## Reader

`Hammer2Reader(ImageData)` works on a store-backed image:

- scans all four volume-header zones, validates magic/version and the three
  CRC32C fields, selects the highest `mirror_tid`;
- reads the super-root, enumerates PFS roots, and mounts `DATA` if present,
  otherwise the first non-`LOCAL` PFS, otherwise the first PFS.  All PFS
  labels are exposed (`PfsCount`, `PfsLabelList`, `VolumeName` = mounted
  label);
- discovers directory trees breadth-first so hardlink targets stored in a
  different directory resolve globally; collapses nothing (names are
  case-sensitive), rejects directory cycles, guards depth at 64, and builds
  sorted `ReadDir` results;
- verifies every blockref check (XXHASH64, CRC32C, SHA192, FREEMAP), decodes
  inline and long directory names, reads embedded and extent data, handles
  LZ4 and zlib compression plus autozero, and exposes metadata
  (uid/gid/mode/timestamps), symlinks, devices, FIFOs, sockets, hardlink
  identities and link counts;
- marks `IsComplete = false` and continues gracefully on corrupt checksums,
  unreadable data blocks, bad entries or unsupported special files; a missing
  valid volume header, invalid super-root or missing PFS throws
  `InvalidOperationException`.

Limitations: single-volume only; snapshots, clones/reflink, encryption,
quotas/ACLs, xattrs, PFS management and journal/recovery replay are not
interpreted; only the latest on-disk tree is exposed; multi-volume clusters
are not assembled; the reader does not verify freemap allocation coverage.

## Writer

`Hammer2Writer` produces a fresh single-volume HAMMER2 filesystem.  Since the
minimum volume is 8 GiB, it is a streaming writer (`SupportsStreaming`):
`WriteFsTo(Stream, Fs)` requires a seekable stream and writes only metadata
and data blocks, setting the final logical length.  `WriteFs` (byte[]) throws
`InvalidOperationException`.  On filesystems with sparse support the output
occupies only a few MiB for a typical tree.

- Options (prefix `hammer2`):
  - `label`: PFS label (UTF-8, 1..255 bytes, no `/` or NUL; default `DATA`);
  - `size`: volume size in bytes (default 0 = `FsSize` or 8 GiB).  Must be
    at least 8 GiB and a multiple of 8 MiB.
- Writes four identical CRC-checked volume headers (mirror_tid 0x10), a
  super-root inode with one PFS root reference (with `PFSROOT` flags and
  `pfs_inum` past the last allocated inode), and a 32 KiB freemap leaf with
  the reserved 324 MiB prefix and all allocations marked.
- User inodes start at 0x400 as in `makefs`; all blocks are allocated
  sequentially from 0x14400000 with power-of-two alignment (1 KiB inodes,
  4 KiB indirect blocks, data blocks from 1 KiB to 64 KiB).
- Supports regular files, directories, symlinks, character/block devices,
  FIFOs, sockets and hardlinks (shared inode with `nlinks` and alias dirents).
  Files/symlinks <= 512 bytes use embedded direct data; larger ones use
  64 KiB data extents and indirect block trees (including > 4 chunks / > 32
  leaves).  Directory entries > 64 bytes use a 1 KiB name block.  All block
  checks use XXHASH64; output data is uncompressed.
- Rejects: `null`, xattrs (root or items), empty/`.`/`..`/NUL/slash names,
  names > 255 UTF-8 bytes, duplicate names in a directory, empty/NUL/>65535
  byte symlink targets, hardlinks to directories or with mismatched types,
  invalid labels/sizes, directory depth > 64, content that would not fit in
  the first 1 GiB zone (or the chosen volume), and non-seekable streams.

`store out.img ramfs hammer2` uses the streaming path.  Note that a
filesystem/tool that does not preserve holes may materialize the full 8 GiB.

## Validation

- `makefs -t hammer2` (kusumi/makefs) built 8 GiB real images from a directory
  tree with mixed-case/long names, embedded/large files, LZ4 and zlib
  compression, subdirectories, a 12-entry directory, symlink and hardlink.
  `fsck_hammer2` (kusumi/lh1) reports them clean (`rc=0`).
- Writer output (8 GiB full tree: embedded/boundary/200k/300k files, 40-entry
  directory, 200-byte names, long symlink target, 3-way hardlinks, devices,
  FIFO/socket, 10-level nesting; and a 16 GiB volume) passes `fsck_hammer2`
  with `rc=0`, parses in `hammer2 show`, and passes the independent Python
  checker (`RESULT: OK`).
- The Python checker validates volume-header CRCs/geometry/`volu_loff`,
  super-root/PFS, blockref checks, inode metadata, directory names/flags,
  file data (including LZ4/zlib decompression), hardlink link counts, freemap
  entries and SHA-256 of every file.
- No DragonFly BSD kernel was available for a mount test; validation relies
  on the real DragonFly-derived `makefs`, `fsck_hammer2` and `hammer2 show`
  tools plus the independent Python checker.
