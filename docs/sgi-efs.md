# SGI IRIX EFS (`fs.sgi-efs`, read/write)

EFS (Extent File System) is the filesystem used by SGI IRIX before XFS,
including IRIX install/software CD-ROMs that carry an SGI volume header and
an EFS partition instead of ISO 9660.

- Plugin: `fs.sgi-efs` (aliases `irix-efs`, `irix`, `sgi`, `efs-irix`,
  `irix5-efs`), **read/write**. The rCore easy-fs plugin keeps the `fs.efs`
  name, so SGI EFS is exposed separately.
- Code: `Plugins/NyaFsAncientFs/SgiEfs{Format,Reader,Writer,FilesystemPlugin}.cs`.
- Extensions: `efs`, `sgi-efs`. Detection is content-based.
- Fixture: `NyaFsTests/Fixtures/sgi-efs/cobalt-webservers.img.gz` (real
  23,465,984-byte SGI CD image, gzip 754 KiB).

## Layout

- Basic block size is always **512 bytes**; all multi-byte fields are
  big-endian. A raw EFS partition starts at block 0 (boot block); an SGI
  disk/CD starts with a 512-byte volume header (`vh_magic` `0x0BE5A941`,
  checksum sum of 128 big-endian u32 words = 0). Partition table entries at
  offset 312 (16 entries of `nblks`, `firstlbn`, `type`) identify EFS
  partitions; both type 5 (`SGI_SYSV`) and type 7 (`SGI_EFS`) are read.
- Superblock at EFS block 1 (92 bytes):
  `fs_size` @0, `fs_firstcg` @4, `fs_cgfsize` @8, `fs_cgisize` @12 (inode
  blocks per cylinder group), `fs_sectors` @14, `fs_heads` @16, `fs_ncg` @18,
  `fs_dirty` @20, `fs_time` @24, `fs_magic` @28 (`0x00072959` old /
  `0x0007295A` grown), `fs_fname[6]` @32, `fs_fpack[6]` @38,
  `fs_bmsize` @44, `fs_tfree` @48, `fs_tinode` @52, `fs_bmblock` @56,
  `fs_replsb` @60, `fs_lastialloc` @64, spare @68..87, `fs_checksum` @88.
  The checksum is the SGI pair-XOR/rotate-left checksum over the first 88
  bytes (new algorithm with carry; reader accepts old or new, writer emits
  the new one with old magic).
- Allocation bitmap: `fs_bmsize` bytes at block 2 for old magic (or
  `fs_bmblock` on grown/new-magic volumes), MSB-first, **1 = free, 0 = used**;
  `fs_tfree` is the count of free bits. `NyaFsTests` fixture checks the
  bitmap/`tfree` agreement on the real image.
- Cylinder groups: `fs_ncg` groups of `fs_cgfsize` blocks starting at
  `fs_firstcg`; the first `fs_cgisize` blocks of each group hold inodes.
  Inode number → group/block/slot:
  `cg = ino / (cgisize * 4)`,
  `bb = firstcg + cg*cgfsize + ((ino % (cgisize*4)) / 4)`,
  slot `ino & 3` (4 inodes per 512-byte block). Inode 2 is the root inode.
- Inode (128 bytes): `di_mode` @0 (file type + 07777 permissions),
  `di_nlink` @2, `di_uid` @4, `di_gid` @6, `di_size` @8,
  `di_atime`/`di_mtime`/`di_ctime` @12/16/20, `di_gen` @24,
  `di_numextents` @28, `di_version` @30, `di_spare` @31, union @32..127.
- Extents (8 bytes): `magic:8 (0)`, `bn:24` (EFS block), `length:8`
  (1..248 blocks), `offset:24` (logical block offset in file).
  `di_numextents <= 12`: up to 12 descriptors directly in the inode union.
  `di_numextents > 12`: inode union holds indirect-vector descriptors;
  `di_extents[0].ex_offset` is the number of indirect descriptors, each
  points to `ex_length` contiguous blocks (64 extents per block) holding
  the leaf descriptors; `di_numextents` is the total leaf count.
- Directories are files whose data consists of 512-byte blocks:
  `db_magic = 0xBEEF` @0, `db_firstused` @2 (lowest entry offset >> 1),
  `db_slots` @3 (number of used slots), then `space[508]` @4. The slot
  array at `space[0..slots-1]` stores each entry offset right-shifted by
  one; entries live at even offsets packed downward from the end:
  `u32 inode`, `u8 namelen`, `name[namelen]` (no NUL), padded to an even
  total size `6 + namelen - (namelen & 1)` (max name 255 bytes).
  Directories contain `.` and `..`; nlink is `2 + subdirectory_count`.
- Symlinks (`0120000`): target inline in the 96-byte union when
  `di_numextents == 0` and target ≤ 96 bytes; otherwise stored through
  extents like a regular file.
- Character/block devices: union `{ u16 old_dev; u32 new_dev; }`.
  `old_dev != 0xFFFF` encodes major `(old >> 8) & 0x7F`, minor `old & 0xFF`;
  otherwise `new_dev` encodes major `(new >> 18) & 0x1FF`, minor
  `new & 0x3FFFF`. FIFO (`010000`) and socket (`0140000`) have no data.
- No creation time exists in EFS: `atime/mtime/ctime` are 32-bit Unix
  seconds; `di_gen` is the inode generation field. EFS has no xattrs/ACLs in
  this implementation.

## Reader

`SgiEfsReader` accepts raw EFS partitions and complete SGI volume-header
images. It validates the superblock magic, geometry, bitmap coverage, volume
bounds and checksum (a zero checksum field is accepted as "unset"); a dirty
volume (`fs_dirty != 0`) or malformed extents/directories sets
`IsComplete = false` while still exposing readable items. It reads:

- direct and indirect extent trees (including files > 12 extents);
- multi-cylinder-group inode tables (real fixture has 5 groups);
- multi-block directories, all file types, inline and remote symlinks,
  old/new device encodings, hardlink identity via `InodeId`/`LinkCount`;
- root UID/GID/mode (`TryGetRootFsItem`) and directory identity
  (`efs:<inode>`), `VolumeName` (`fs_fname`), `PackName` (`fs_fpack`),
  geometry, free counters, magic, dirty flag, `BaseOffsetBytes`.

Limits: read-only path supports images fitting `byte[]` (≤2 GiB in practice),
no xattr/ACL, no extended/grown bitmap relocation needed for reading (block
numbers come from inodes), no filesystem journal/fsck (EFS has none).

## Writer

`SgiEfsWriter` builds a fresh raw EFS partition (no SGI volume header; wrap
it in an SGI disk label with `rdbtool`/DVH tools if needed):

- one cylinder group (`ncg = 1`), `firstcg = align_up(max(32,
  2+bitmap_blocks), 32)`, `cgfsize = total - firstcg`, `cgisize` sized from
  the number of inodes (minimum 4 inode blocks), old magic `PFS`-style
  `0x00072959` with new checksum, bitmap at block 2, geometry options;
- contiguous data allocation per node, split into ≤248-block extents;
  >12 leaf extents automatically use indirect descriptors and indirect
  blocks (checked in tests with a 2,000,000-byte file: 16 extents + 1
  indirect block);
- directory entries packed into multi-block 512-byte directory blocks
  (`.`, `..`, then children; nlink = 2 + subdirs); all nodes get sequential
  inode numbers starting at 3 (root = 2);
- all item types: regular files, directories, inline/remote symlinks,
  character/block devices with old or new encoding, FIFO, socket;
- UTF-8 filenames (1..255 bytes, `/` and NUL rejected), 16-bit UID/GID,
  permissions (07777), timestamps, empty files/directories;
- checks duplicate exact names per directory, invalid names, UID/GID/device
  ranges, volume labels > 6 Latin-1 bytes, non-512-multiple/too-small
  `FsSize`, and tree exceeding the chosen volume.

Options (`set ramfs efs.<name> <value>`):

| Option | Default | Meaning |
|---|---|---|
| `efs.name` | `NYAEFS` | `fs_fname` label, up to 6 Latin-1 chars |
| `efs.pack` | `NOPACK` | `fs_fpack` pack label, up to 6 Latin-1 chars |
| `efs.blocks` | `4096` | Volume size in 512-byte blocks when `FsSize` is unset (auto-grows) |
| `efs.sectors` | `32` | Geometry sectors/track stored in superblock |
| `efs.heads` | `10` | Geometry heads stored in superblock |

`FsSize` (must be a multiple of 512) takes precedence; without `FsSize` or
`efs.blocks`, the writer starts at 2 MiB (4096 blocks) and doubles until the
tree fits. Limits: one cylinder group, no volume-header generation, no
hardlink identity (items with `HardlinkId` are written as separate regular
files), no xattr/ACL, no editing of an existing volume, output limited by
`byte[]`/8 GiB EFS 24-bit extent offsets.

## Verification

- Fixture `cobalt-webservers.img.gz`: real SGI CD “Performance Co-Pilot for
  Webservers 1.1” (23,465,984 bytes), SGI volume header (`0x0BE5A941`,
  checksum valid), partition index 7 type 5 at block 64, EFS superblock
  `fs_size=40032`, `firstcg=32`, `cgfsize=8000`, `cgisize=64`, `ncg=5`,
  `bmsize=5004`, `tfree=38156`, `tinode=1257`, `lastialloc=22`. Root has 7
  entries (`.IM`, `.IM_270`, `CDgrelnotes`, `CDrelnotes`, `RELEASE.info`,
  `dist`, `relnotes`); nested files include 386,729-byte
  `dist/pcp_web.man` and 359,716-byte `dist/pcp_web.sw`. Pinned SHA-256
  values include `RELEASE.info` `6576aa77...537da`, `pcp_web.man`
  `b0b17d3b...50a2d`, `pcp_web.sw` `7cb4bbd4...eb16`.
- `NyaFsTests/SgiEfsTests.cs` (7 tests): real fixture reader and plugin
  import; SGI volume header wrapper (partition types 5 and 7, bad checksum);
  writer full-tree round-trip with metadata, 200-byte name, UTF-8/Latin-1
  names, 2,000,000-byte indirect-extent file, 300,000-byte multi-extent file,
  inline and remote symlinks, old/new device encodings, FIFO/socket, nested
  dirs, import path; 320-entry multi-block directory, explicit `efs.blocks`
  and auto-size; invalid input (duplicates, names, labels, UID ranges,
  devices, small volumes, malformed real/truncated/checksum images).
- Independent oracle [`jkbenaim/efsextract`](https://github.com/jkbenaim/efsextract)
  (built from source, linked with libcdio/libiso9660): lists the real CD
  (all expected entries and nested files) and extracts it byte-for-byte;
  writer output wrapped in a synthetic SGI volume header (partition 7 type
  5) is listed by `efsextract -l` with all root/nested entries and extracts
  `hello.txt`, `big.bin` (300,000 B) and `huge.bin` (2,000,000 B indirect
  extents) with SHA-256 matching the generated patterns; remote long
  symlink target matches. (`efsextract` itself reports a limitation reading
  inline symlinks and does not decode new-style device numbers; both are
  covered by `SgiEfsTests` and follow NetBSD `sys/fs/efs` / Linux `fs/efs`
  layouts.)
- Other references: Linux `fs/efs` (`super.c`, `inode.c`, `namei.c`,
  `efs.h`, v5.10), NetBSD `sys/fs/efs` (`efs_sb.h`, `efs_dinode.h`,
  `efs_dir.h`, `efs_extent.h`, `efs_subr.c`, `efs_vfsops.c`,
  `efs_vnops.c`), `sophaskins/efs2tar`, `vitorpy/efs-extract` and
  `senjan/fuse-efs` for cross-checking structures and tool behavior.
