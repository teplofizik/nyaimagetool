# NyaImageTool 1.4.0

NyaImageTool 1.4.0 bundles `NyaFs` **1.27.0**, `NyaLZO` 1.0.4 and `NyaXZ` 1.0.4.
This is a major filesystem release: hardlink identity across all main
filesystems, modern ext4 with the full mke2fs default profile and htree
directories, full XFS extended attributes with sparse inode chunks, NTFS
symlinks/reparse and LZNT1 compressed files, and many new filesystem
readers/writers.

## Highlights

### Hardlink identity

Readers expose `FilesystemEntry.InodeId` / `LinkCount`, the universal model
carries `HardlinkId`, and writers implement `IFilesystemHardlinkBuilder` so a
hardlink group becomes one inode with several names instead of duplicated data:

- ext2/3/4 and XFS (shared inode, `i_links_count` / `di_nlink`);
- UFS1/2, ReiserFS, GFS2, OCFS2, JFS;
- Btrfs (shared inode, `EXTENT_DATA_REF` for each name);
- NTFS (one MFT record, several named `FILE_NAME` attributes plus `$I30`
  entries);
- APFS (shared inode, several drecs + sibling link/map records);
- HFS+/HFSX (Apple indirect inode: hidden `HFS+ Private Data`, `iNode<CNID>`,
  `hlnk`/`hfs+` link records, first/prev/next chain).

Directories are never hardlinked; metadata/content comes from the first name.

### ext4

- Modern ext4 writer: 256-byte inodes (`i_extra_isize`, `i_crtime`),
  `metadata_csum` (crc32c for sb/GDT/inode/bitmap/extent/dir/xattr/backup
  superblocks), `64bit` (64-byte group descriptors, high halves), `filetype`.
- `inline_data` (option `ext4.inline-data`, default off): files and
  directories up to 128 bytes in `i_block` (60 bytes) + `system.data` inode
  xattr; reader handles both forms.
- mke2fs default feature profile: `ext_attr`, `flex_bg` (metadata packed per
  flex group), `sparse_super` (backup groups 0/1/3/5/7...), `resize_inode`
  (unlinked inode 7 + reserved GDT blocks), `orphan_file` (unlinked inode 12),
  `large_file`, `huge_file`, `dir_nlink`, `signed_directory_hash`.
  `dumpe2fs -g` matches `mke2fs` group layout at the tested sizes.
- `dir_index` htree reader and writer: `dx_root` / `dx_node` / leaf blocks,
  HALF_MD4 hashes, dx checksums, up to two levels (millions of names).
- Fixes: UTF-8 directory names use byte length (Cyrillic and other non-ASCII
  names no longer truncated); device nodes use the kernel `old_encode_dev`
  encoding (`(major << 8) | minor`) and are actually stored (previously `0:0`).
- ext2/ext3 keep their legacy layout.

### XFS

- Extended attributes beyond shortform: v5 attr fork (`di_aformat=2`) with
  hash-sorted `ATTR3_LEAF` blocks, `ATTR3_NODE` for multiple leaves, and
  `ATTR3_RMT` remote value blocks for values up to 64 KiB (multi-block), all
  with v5 `owner/blkno/uuid/lsn` and CRC32C.
- `xfs.sparse` option: `SPINODES` inode-chunk feature (`features_incompat=0x3`,
  `spino_align=4`); reader decodes sparse inode records (`ir_holemask`).

### NTFS

- Symlinks/reparse points (read + write): `$REPARSE_POINT` reader for
  `IO_REPARSE_TAG_SYMLINK`, `IO_REPARSE_TAG_MOUNT_POINT`,
  `IO_REPARSE_TAG_LX_SYMLINK` (WSL) and ntfs-3g's Interix form; writer supports
  `ntfs.symlink-tag` = `lx` (default: `LX_SYMLINK`, exact under ntfs-3g/WSL) or
  `windows` (`SYMLINK` with `\??\C:\...` substitute names and relative flag);
  resident and non-resident reparse data up to 16 KiB; directory reparse
  points.
- Compressed file reading (LZNT1): compression units, raw incompressible
  units, compressed units with 4 KiB LZNT1 chunks and sparse tails, partial
  last units, malformed-stream safety.
- Fix: multi-run runlists are read as `Lcn + (cluster - runVcn)` (fragmented
  `$MFT` and files no longer decode to the wrong location).

### New filesystem readers/writers

- **NTFS** 3.1 (fresh volume writer, reader, hardlinks, symlinks, LZNT1).
- **XFS v5** (writer + reader: dirs, symlinks, devices, xattrs, sparse inodes).
- **Btrfs** (reader + fresh-image writer: zlib/LZO/zstd compression, xattrs,
  data checksums, superblock mirrors; reader for RAID profiles).
- **HFS+ / HFSX** (reader + writer: Unicode/FormD, HFSX case-sensitive,
  extents overflow, symlinks/devices/fifo/socket, xattrs, hardlinks).
- **APFS** (container/volume reader + writer: populated volumes, xattr data
  streams, multiple volumes via `apfs.split-volumes`, hardlinks).
- **HFS classic** (writer; reader existed earlier).
- **OCFS2**, **GFS2**, **UFS1/FFS**, **UFS2**, **ReiserFS 3.6** (reader +
  writer), JFS/JFS2 write, Minix v1/v2/v3 write.
- Educational filesystems (`NyaFsEducational`): xv6, easy-fs (rCore), ucore
  SFS, OS/161 SFS.
- Retro/disk formats (ancient-fs plugin): TRS-80 DMK/CP/M, TRSDOS/LS-DOS/
  NEWDOS/80/DOSPLUS/MultiDOS (DMK + HDV), CoCo Disk BASIC, Commodore
  d64/d71/d81, Apple DOS 3.3, Acorn DFS, OS-9 RBF, TR-DOS, ANDOS, MicroDOS,
  NORD, RT-11, UNIX V6, MFS, and related readers.
- More container/bootloader plugins: UF2, Intel HEX, Android sparse/super,
  AVB vbmeta, QCDT, Nokia NB0, Samsung DHTB, Spreadtrum PAC, MTK LK/package,
  DHTB, D-Link DLK6/SEAMA/FPKG/DIR-600M/RTL/DWR-921, TRX, Netgear CHK, ASUS
  footer, Luxul LXL, BDL, Sony DAT/TPZL, PocketBook SWUPDATE, Xiaomi HDR1,
  FullHan HUFH, HFS+/HFSX, APFS, Philips Titan, Parrot PLF, Instar BNEG,
  Reolink PAK, TEEGRIS TZAR, STfs, MPFS2, SMARTFS, EepromFS, MjolnFS, OSFS,
  NASA EEFS, JetHome JEEFS, JFFS2/YAFFS2, UBIFS/UBI, ISO9660/UDF, EROFS, F2FS,
  CramFS, ROMFS, exFAT, FAT, and others documented in `docs/`.

### Cross-cutting

- Unified timestamps: `FilesystemEntry.Created/Modified` are read and written
  through `IFilesystemTimeBuilder` (ext2/3/4, XFS, Btrfs, NTFS, APFS, F2FS,
  EROFS, JFS, UFS1/2, ReiserFS, GFS2, OCFS2, HFS+/HFS classic, FAT/exFAT,
  SquashFS 4.0, UBIFS).
- Sockets are forwarded through `BaseFsWriter` / imported by `BaseFsReader`
  (exFAT rejects them instead of creating an empty file).
- `docs/oracles.md`: reference generation and verification commands for each
  filesystem (fsck, mount, TSK, debugfs, dump tools).

## Compatibility

- `NyaImageTool` and bundled plugins: **1.4.0**, net10.0, win-x64
  framework-dependent (requires .NET 10 runtime).
- Packages: `NyaFs` 1.27.0, `NyaLZO` 1.0.4, `NyaXZ` 1.0.4.
- All existing CLI commands and layout schema (`schema: 1`) are unchanged.

## Verification

- Development suite: **1515** tests (1433 fast + 82 heavy).
- Public repository suite: **1289/1289**.
- Per-format oracles (WSL, kernel 6.18): `e2fsck -fn` (ext4 modern/default/
  htree/inline, incl. `dumpe2fs -g` byte-identical to mke2fs), `xfs_repair -n`
  + `xfs_db` + `crc_scan.py`, `ntfsfix -n` + ntfs-3g mount/readlink/compressed
  readback, `fsck.hfsplus -fn`, `apfsck -cuw`, `btrfs check`, `fsck.gfs2`,
  `fsck.ocfs2`, `jfs_fsck`, `reiserfsck`, plus TSK and independent Python
  checkers. Details per format are in `docs/ext4.md`, `docs/xfs.md`,
  `docs/ntfs.md`, `docs/hfsplus.md`, `docs/apfs.md`, `docs/hardlinks.md`,
  `docs/oracles.md`.

## Upgrade notes

- Consumers of the NuGet package: update `PackageReference NyaFs` to `1.27.0`;
  new APIs are additive (`IFilesystemHardlinkBuilder`, `IFilesystemTimeBuilder`,
  `FilesystemEntry.InodeId`/`LinkCount`, `FilesystemItem.HardlinkId`, socket
  forwarding).
- ext4 output is now the mke2fs default profile (256-byte inodes,
  `metadata_csum`, `64bit`, `flex_bg`, `sparse_super`, `resize_inode`,
  `orphan_file`, htree dirs). Use `ext4.inline-data true` to enable inline
  data. ext2/ext3 output is unchanged.
- Hardlinked files are now rebuilt as shared inodes (one data copy) instead of
  duplicated files; rebuilt images may be smaller.
- XFS xattrs support full leaf/node/remote values; `xfs.sparse true` enables
  the sparse inode feature (default off).
- NTFS symlinks are written with the `lx` reparse tag by default; use
  `ntfs.symlink-tag windows` for Windows-oriented symlink records.
- See `todo.md` and the per-format docs for known limitations.
