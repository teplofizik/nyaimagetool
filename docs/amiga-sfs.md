# Amiga Smart File System (SFS\0 / SFS\2)

Amiga Smart File System (SFS) is the modern native filesystem of AmigaOS 4
and MorphOS, also available for AmigaOS 3.x. NyaFs supports both classic
`SFS\0` (structure version 3) and `SFS\2` (version 4, AmigaOS 4 / MorphOS)
with separate read/write plugins:

- `fs.amiga-sfs` — classic `SFS\0` (aliases `smart-sfs`, `amiga-sfs`,
  `amiga-sfs0`, `sfs0`, `sfs-0`, `sfs-v3`, `smartfilesystem`,
  `smart-filesystem`; extensions `sfs`, `sfs0`), format name `amiga-sfs`.
- `fs.sfs2` — `SFS\2` (aliases `sfs2`, `sfs-2`, `amiga-sfs2`,
  `morphos-sfs`, `morphos`, `sfs-v4`, `smartfilesystem2`; extension `sfs2`),
  format name `sfs2`.

> `fs.sfs` with alias `sfs` is the unrelated **ucore Simple FS**; see
> [sfs.md](sfs.md). Use `amiga-sfs`/`sfs0` or `sfs2` for Amiga SFS.

Code: `Plugins/NyaFsAncientFs/SfsFormat.cs`, `SfsReader.cs`, `SfsWriter.cs`,
`AmigaSfsFilesystemPlugin.cs`, `AmigaSfs2FilesystemPlugin.cs`.

## On-disk format

All integers are big-endian; the volume is divided into filesystem blocks of
512..32768 bytes (power of two). Every metadata block starts with an
8-byte header `id`, `checksum`, `ownblock` (12 bytes total) and is checksummed
so that `sum(all longwords) + K == 0` modulo 2^32, where `K = 1` for
`SFS\0` and `K = 2` for `SFS\2`.

- **Root blocks** at block 0 and `totalblocks - 1`: id `SFS\0`/`SFS\2`,
  structure version 3/4, creation date, flags (`0x80` case-sensitive,
  `0x40` recycled), byte span, total block count and block size, plus the
  pointers to the bitmap, admin space, root container, extent B-tree root and
  object-node tree root.
- **Bitmap** (`BTMP`): `.` `(blocksize-12)*8` bits per block, MSB-first;
  `1` = free. Reserved start/end, admin areas and file data blocks are used.
- **Admin space** (`ADMC`): 32-block admin areas (`(blocksize-24)/8`
  `(space, bits)` entries per ADMC block, 32-bit MSB-first bitmaps where 1 =
  used). Metadata blocks live in admin areas, not in the data region.
- **Object containers** (`OBJC`): doubly linked chains of records with
  parent object node and next/previous links. Records carry UID/GID, object
  node, protection, data field (`firstdirblock`/hashtable for directories,
  first extent key for files, soft-link block for links), size (32-bit in
  `SFS\0`, 48-bit in `SFS\2`), modification time, bits (directory `0x80`,
  soft link `0x40`, hidden `0x01`, undeletable `0x02`, quick dir `0x04`,
  hard link `0x20`), NUL-terminated name and comment.
- **Hash tables** (`HTAB`): `(blocksize-16)/4` slots; each child is linked
  through its node-tree `next` pointer. Hash = name length, then
  `h = (h*13 + upper(c)) & 0xFFFF` with Amiga international case folding.
- **Object-node tree** (`NDC `): fixed root pointer, leaf entries
  `(container_block, next_hash_node, hash16)` (10 bytes), index entries
  `(child_block << shift) | full` (4 bytes); in `SFS\2` `shift = 1`, in SFS\0
  `log2(blocksize) - 5`.
- **Extent B-tree** (`BNDC`): one tree for the volume keyed by first data
  block; leaves store `(key, next, prev, blocks)` — `blocks` is 16-bit in
  `SFS\0` and 32-bit in `SFS\2`. The first extent's `prev` is
  `0x80000000 | objectnode`.
- **Root container**: holds the root object record (node 1, volume label) and
  a 36-byte root-info trailer with deleted block/file counters, free block
  count, creation date and five allocator pointers.
- **Soft links** (`SLNK`): parent node, target path from offset 24.
- **Special blocks**: `TROK` clean transaction marker at
  `rootobjectcontainer + 2`; `TRFA`/`TRST` pending redo state is not replayed
  by this reader.

Hidden entries (including the default `.recycled` directory, bits `0x87`)
are not returned by `ReadDir`.

## Reader

`SfsReader` supports raw partitions and Amiga RDB/HDF containers (RDB
partitions with matching SFS DOS types are located automatically), block
sizes 512..32768, both endian-neutral byte orders (format is big-endian),
32-bit/48-bit sizes, multi-block directories and multi-level extent B-trees,
soft links, Latin-1 names up to 107 bytes, comments as
`user.sfs.comment` xattrs, UID/GID and protection mapping, timestamps
(Amiga epoch 1978-01-01; created-1978 fallback zero = 1978-01-01).

- Both root copies are tried; if the primary root checksum is bad the
  secondary copy is accepted and `IsComplete` becomes `false`.
- File reads follow the extent chain with cycle/bounds checks and return the
  data available; a missing/corrupt extent, curl/loop, bad block header,
  truncated data or unreadable directory marks `IsComplete = false`.
- Directory chains have cycle/depth guards; directory identity is
  `sfs:<objectnode>`.
- Damage does not throw after construction: bad files return partial/empty
  data and invalid directories are skipped.
- Protection conversion reuses the SFS low-four inverted AmigaDOS bits
  (`R/W/E/D` map to the same POSIX group bits convention as PFS3; e.g. stored
  `0x0F` -> `0777`, `0x08` -> `0444`).

Limit: files are read into a `byte[]` (up to `Int32.MaxValue`); pending
`TRFA`/`TRST` redo transactions are not replayed; hard-link identity is not
modelled (a hard-link bit is treated as a plain file entry).

## Writer

The writer builds a fresh clean volume (no in-place edits):

- Options (prefix `amiga-sfs` / `sfs2`):
  - `name` — volume label, 1..107 Latin-1 characters, no `:`, `/`, controls
    or `0x7F..0x9F`; default `NYASFS0` / `NYASFS2`.
  - `blocksize` — power of two 512..32768; default `512`.
  - `blocks` — explicit volume size in filesystem blocks when `FsSize` is not
    set (`0` = automatic).
  - `recycled` — create the hidden `.recycled` directory and set root bit
    `0x40`; default `true`.
  - `case-sensitive` — set root bit `0x80`, use case-sensitive hash/lookup
    and permit names differing only by case; default `false`.
- `FsSize` is honoured exactly when set and must be a multiple of the block
  size. Automatic sizing starts at 4 MiB and grows in 4 MiB steps until the
  tree fits. Images are built in memory (<= 2 GiB).
- Fresh layout: root blocks 0 and `total-1`, metadata in 32-block admin areas
  (`R=2`), bitmap after admin areas, then contiguous file data. Multiple
  admin areas are allocated automatically when metadata exceeds 31 blocks.
- Multi-block object containers, hash tables with proper collision chains,
  multi-level `NDC ` object-node trees (up to 3+ levels) and a bulk-built
  balanced `BNDC` extent B-tree (supporting 3+ levels) are generated.
- Files: empty or contiguous multi-block extents (split at 65535 blocks in
  `SFS\0`), up to the variant's file size limit.
- Directories, flattish trees up to depth 64, Latin-1 names <=107 bytes,
  symlinks (target up to `blocksize-25` bytes, stored as `SLNK` blocks),
  UID/GID (16-bit), POSIX mode via protection mapping, modification times,
  comments from the `user.sfs.comment` xattr (<=79 bytes).
- Rejects devices (char/block), FIFO/socket, invalid names/controls/`.`/`..`/
  `:`/`/`, duplicates under the selected case mode, `.recycled` collisions
  when recycled is enabled, invalid/too-long symlink targets, comments >79
  bytes, invalid options, misaligned/too-small volumes.

Hard links are written as duplicate files (no SFS hardlink identity). The
writer does not implement recycled-file deletion/journal transactions because
it always creates a fresh volume.

## Validation

- Independent Python tool `tools/checkers/sfs/sfs_tool.py`:
  - `gen sfs0|sfs2 <out.img[.gz]>` builds the committed fixtures.
  - `check <image[.gz]>` verifies both root blocks, checksums/ownblock,
    containers/record chains, hash tables, object-node tree (including full
    bits), extent B-tree/chains, admin-space bits, bitmap/free count and
    recycled counters.
- Fixtures:
  - `NyaFsTests/Fixtures/sfs/sfs0-sample.img.gz` — 4 MiB, 512-byte blocks,
    label `SFS0FIX`, 128 files/4 dirs, nested `subdir/deep`, `many` with 120
    entries, 300000-byte pattern file, Latin-1 name, read-only file, long
    104-byte name, comment, symlink.
  - `NyaFsTests/Fixtures/sfs/sfs2-sample.img.gz` — 4 MiB, 1024-byte blocks,
    label `SFS2FIX`, same tree structure.
  - `NyaFsTests/Fixtures/sfs/sfs2-rdb.hdf.gz` — real 4 MiB HDF with RDB
    partition `DH0` (`SFS\2`), generated/populated with `amidisk`, checked OK.
- Third-party reference/oracle: `ilehtoranta/CopperFS` (`documentation` and
  `AmigaSmartFileSystemReadOnlyCore`, `AmigaSmartFileSystemFormatCore`) and
  `alfishe/amidisk` Python implementation + specification
  (`F:\NYAFS\temp\sfs\amidisk\doc\sfs2-format.md`). `amidisk` strict
  `check(deep=True)` validated both fixtures, the RDB image and C# writer
  outputs across SFS\0/SFS\2 with 512, 1024, 4096-byte blocks and the
  6050-file/2200-extent 3-level tree volume, reading back all sampled files
  (including 70000-byte/300000-byte files and 130-entry directories).
- Tests: `NyaFsTests/AmigaSfsTests.cs` (14 tests: both fixtures, RDB,
  writer round-trips for SFS\0/SFS\2 and block sizes, auto/explicit size,
  no-recycled/case-sensitive, 32768 block, 3-level node/extent trees and
  multi-admin areas, invalid input, root fallback/damage/cycle, pipeline).
