# Amiga PFS3 / PFS2 and RDB (`fs.pfs3`, `image.amiga-rdb`)

[PFS3](https://github.com/metaneutrons/pfs3) (Professional File System 3)
and its PFS2/AFS/multiuser variants are big-endian Amiga filesystems with
512-byte data sectors, 1024/2048/4096-byte reserved metadata blocks,
anode-based extent chains and directory blocks with long filenames.

- Filesystem plugin: `fs.pfs3` (aliases `pfs`, `pfs2`, `pfs-3`,
  `amiga-pfs`, `professional-file-system`), **read/write**.
- Composite image plugin: `image.amiga-rdb` (aliases `rdb`, `amiga-rdb`,
  `amigahdd`, `amiga-partition-table`), read-only, exposes each RDB
  partition as a lazy child image.
- Code: `Plugins/NyaFsAncientFs/AmigaRdb.cs`,
  `AmigaRdbImagePlugin.cs`, `Pfs3Format.cs`, `Pfs3Reader.cs`,
  `Pfs3Writer.cs`, `Pfs3FilesystemPlugin.cs`.
- Fixtures: `NyaFsTests/Fixtures/pfs3/small.hdf.gz` (320 KiB, `TestVol`,
  partition `DH0` at 0x10000) and `pfs.hdf.gz` (8 MiB real AmiFuse/rdbtool
  PFS3AIO volume, partition `PDH0` at 0x3F000, 15876 blocks).

## Disk types and geometry

Reader disk types: `PFS\1` (`0x50465301`), `PFS\2` (`0x50465302`, extended
format), `AFS\1` (`0x41465301`), `muAF` (`0x6D754146`) and `muPF`
(`0x6D755046`). RDB DOS types additionally recognise `PFS\3`, `PDS\1..3`
and OS-9 (`OS9\0..3`) for partition reporting.

- Boot block is sector 0 (`PFS\1`/`PFS\2`/... magic), rootblock is at
  sector 2 (always 512 bytes), followed by the reserved bitmap block
  inside the rootblock cluster.
- `reserved_blksize` is 1024, 2048 or 4096; data sectors remain 512 bytes.
- Rootblock fields: options, datestamp/creation date, protection, Pascal
  volume name (<= 30 bytes), `lastreserved`/`firstreserved`/`reserved_free`,
  `rblkcluster` (rootblock + reserved bitmap sectors), `blocksfree`,
  `disksize`, rootblock extension pointer, bitmap index array (5 entries
  small / 104 entries large) and anode index array (99 entries small).
- Small-disk and `MODE_SUPERINDEX` large-disk lookup are both read:
  `rootblock -> anode index -> anode block` and
  `extension.superindex[] -> index block -> anode block`.
- Anodes are 12-byte `(clustersize, blocknr, next)` records; split anode
  numbering (`(seqnr << 16) | slot`) and non-split numbering are read.
- Anode blocks (`AB`), index blocks (`IB`), bitmap index blocks (`MI`) and
  data bitmap blocks (`BM`) all use big-endian headers/entries.
- Directory blocks (`DB`) hold variable-length entries: `next/size`,
  signed `ST_*` type (`ST_FILE`, `ST_LINKFILE`, `ST_USERDIR`,
  `ST_SOFTLINK`, `ST_LINKDIR`, `ST_ROLLOVERFILE`), anode, file size,
  creation date, protection, name length and name, NUL comment length, then
  optional extension fields when `MODE_DIR_EXTENSION` is set (`link`,
  `uid`, `gid`, `prot`, `virtualsize`, `rollpointer`, `fsizex`).
- Names are Latin-1, up to 31 bytes without `MODE_LONGFN` and up to 107
  bytes with it; duplicate names are compared case-insensitively (ASCII).
- Soft links are `ST_SOFTLINK` files containing the target path; hard links
  are `ST_LINKFILE` entries sharing the target anode. The reader derives link
  counts and hardlink identity from shared anodes.

## Reader

`Pfs3Reader` accepts a raw PFS partition as well as a complete RDB/HDF
container: `Pfs3Format.TryFindVolume` checks for a raw rootblock first and
otherwise scans RDB partitions for a PFS rootblock. It exposes `VolumeName`,
`TotalBlocks`, `FreeBlocks`, `DiskType`, `Options`, `ReservedBlockBytes`,
`IsComplete`, root UID/GID/mode, directory identity (`pfs3:<anode>`) and
timestamps. Partial/corrupt chains set `IsComplete = false`. File size is
taken from directory entries (including the `fsizex` high bits when
present); `ST_LINKFILE` entries resolve their size from the target anode.

Limits: no journal/deldir recovery, no rollover-file reconstruction beyond
reading its anode chain as a normal stream, no xattrs/ACLs, file data is
materialised as `byte[]` (images limited to `Int32.MaxValue` bytes).

## RDB partitioning (`image.amiga-rdb`)

Reads the standard Amiga Rigid Disk Block at offset 0:

- RDSK magic `RDSK`, block size @0x10 (512/1024/2048/4096, power of two),
  partition list head @0x1C.
- Follows the PART linked list (`PART`, next @0x10, flags @0x14, drive
  name BSTR at 0x24/0x25, DosEnvec at 0x80): surfaces, sectors/track,
  reserved/prealloc, low/high cylinder, boot priority and DOS type.
- Partition byte offset = `low_cyl * surfaces * sectors_per_track *
  block_size`; length covers `high_cyl - low_cyl + 1` cylinders and is
  clipped to the image size. Empty names become `partitionN`, duplicate
  names receive `_2`, `_3`, ... suffixes.
- `GetImages()` returns `ContainedImage` windows (no copy of the whole
  disk); children have an empty `SourceName` so content detection works
  for PFS3/PFS2, OS-9/6809, OS-9/68k, OS-9000, FFS/OFS and unknown
  partitions. `ReadOptions` reports every partition, DOS type, offset and
  size; `ReadDescription` summarises them.
- The plugin is content-detected by the RDSK magic and also lists
  `rdb`/`hdf`/`hda` extensions. No write support: repartitioning an RDB is
  intentionally not implemented.

## Writer

`Pfs3Writer` builds a fresh, clean PFS3/PFS2 volume from a
`LinuxFilesystem` tree:

- allocates the boot block, rootblock cluster with `BM` reserved bitmap and
  correct `BM` header, rootblock extension (`EX`, PFS2 version 0x00130002,
  32 delete-dir slots, `fnsize = 32`), bitmap index blocks (`MI`), data
  bitmap blocks (`BM`), anode index blocks (`IB`) and anode blocks (`AB`);
- picks the number of reserved blocks with the same growth formula as the
  reference PFS3 format code and grows the reserved area if the tree needs
  more index/anode/directory blocks;
- writes root directory anode 5 (`ANODE_ROOTDIR`) and user anodes from 6 in
  split-anode numbering; multi-block directories use linked anode chains
  with one directory block per anode;
- writes directory entries with UTF-8 fallback only for non-Latin-1 link
  targets; names/volume label accept Latin-1 only, up to 107/30 bytes;
- stores each file/symlink in one contiguous anode extent, exact byte size
  (empty files use one reserved zero data block, matching the reference
  writer), and sets `MODE_HARDDISK | MODE_SPLITTED_ANODES |
  MODE_DIR_EXTENSION | MODE_SIZEFIELD | MODE_EXTENSION | MODE_DATESTAMP |
  MODE_EXTROVING | MODE_LONGFN`;
- writes UID/GID (`uid`/`gid` extra fields) when non-zero, 12-bit Amiga
  protection mapping, Amiga dates (50 ticks/second), soft links
  (`ST_SOFTLINK`) and hard links (`ST_LINKFILE` sharing the first entry's
  anode);
- rejects duplicate names (case-insensitive), names > 107 bytes, names with
  control characters, `/`, `:`, `*`, `?`, `.`/`..`, device/FIFO/socket
  items, volume names > 30 bytes, invalid block sizes and images too small
  for the tree.

Options (`set ramfs pfs3.<name> <value>`):

| Option | Default | Meaning |
|---|---|---|
| `pfs3.name` (alias `label`) | `NYAPFS3` | Volume label, up to 30 Latin-1 chars |
| `pfs3.type` | `pfs1` | `pfs1` (`PFS\1`), `pfs2` (`PFS\2`), `afs`, `muaf`, `mupfs` |
| `pfs3.reserved-blksize` | `1024` | 1024, 2048 or 4096 bytes |
| `pfs3.blocks` | `16384` | Volume size in 512-byte sectors when `FsSize` is unset (auto-grows) |

`FsSize` takes precedence over `pfs3.blocks`; without either, the writer
starts at 8 MiB (16384 sectors) and grows in 4 MiB steps until the tree
fits.

Limits: fresh-volume writer only (no editing/append to an existing PFS3
volume), no deldir history, no free-space fragmentation (one contiguous
extent per file), no `MODE_SUPERINDEX` large-disk output (small-disk
indexes cover ~2 GiB byte[] output), no device/FIFO/socket nodes, hard links
only within one logical writer tree, no >4 GiB files.

## Verification

- Fixtures: `small.hdf.gz` – real RDB PFS3 (`DH0`, `TestVol`) read through
  the RDB plugin and directly; `pfs.hdf.gz` – real 8 MiB PFS3AIO volume
  (`PDH0`, 15876 blocks, 13 root entries, `Libs/68060.library` 65476 bytes,
  `SysInfo/SysInfo.guide` 39019 bytes, `S/Startup-Sequence` contains
  `xSysInfo`, 279 files/40 dirs across the tree).
- `NyaFsTests/Pfs3Tests.cs` (9 tests): real fixture reader/import, RDB
  plugin child listing and pipeline inspection/load, writer round-trip with
  UID/GID/mode/timestamps, 70 KB file, empty file, 100+ char name,
  Latin-1 name, soft link, hard link pair, nested dirs; 300-file root and
  170 long-name directory with PFS2 + 2048-byte metadata blocks; explicit
  `pfs3.blocks` with 4096-byte metadata blocks; auto-size; invalid-input
  rejection; invalid RDB/PFS images.
- Independent Rust oracle (`metaneutrons/pfs3` CLI built from source):
  `pfs3 info`/`ls`/`cat` read writer images and fixture contents;
  `pfs3 check` reports **0 errors / 0 warnings** on writer images without
  hard links (and on 300/170 entry, PFS2 2048, 4096-byte metadata
  variants). The writer image with a hard link pair passes all checks except
  the oracle's duplicate-block check, which currently treats the shared
  `ST_LINKFILE` data block as a second owner (its own writer has the same
  semantics; `pfs3 ls`/`cat` and this reader resolve both names correctly).
  The real `pfs.hdf` fixture's upstream metadata reports one free-count
  warning under `pfs3 check` (fixture, not writer output).
- Reader semantics cross-checked with [pfs3fuse](https://github.com/fletto2/pfs3fuse)
  sources (`PFS3_FORMAT.md`, `pfs3.h`, `pfs3.c`) and `metaneutrons/pfs3`
  `libpfs3`; RDB layout follows `amitools rdbtool`.

References:
<https://github.com/metaneutrons/pfs3>,
<https://github.com/fletto2/pfs3fuse>,
<https://amitools.readthedocs.io/en/latest/tools/rdbtool.html>.
