# easy-fs (rCore)

The filesystem of the rCore tutorials (`easy-fs`, BLOCK_SZ = 512) is read and
written (`fs.efs`, aliases `easy-fs`, `easyfs`, `rcore`).

## On-disk layout

- Block 0 is the superblock (`struct SuperBlock`, u32 little-endian):
  magic `0x3B800001`, total blocks, inode bitmap blocks, inode area blocks,
  data bitmap blocks and data area blocks.
- Layout: superblock, inode bitmap, inode area, data bitmap, data area.
  `easy-fs` creates the areas from `inode_bitmap_blocks`:
  `inode_num = inode_bitmap_blocks * 4096`,
  `inode_area_blocks = ceil(inode_num * sizeof(DiskInode) / 512)`
  (128-byte inodes, 4 per block), `data_total = total - 1 - inode_total`,
  `data_bitmap_blocks = (data_total + 4096) / 4097` and
  `data_area_blocks = data_total - data_bitmap_blocks`.
- Inodes are 128 bytes: a 32-bit size, 28 direct u32 block numbers,
  `indirect1`, `indirect2` and a one-byte type (`0` file, `1` directory).
  Inode numbers start at **0** (root); the slot is
  `inode_area_start + ino / 4`, offset `(ino % 4) * 128`.
- Block numbers inside inodes are **relative to the data area**:
  physical block = `data_area_start + id`.
- Directories are arrays of 32-byte entries: a 28-byte NUL-padded name and a
  u32 inode number. There are no `.` and `..` entries; the size is exactly
  `entries * 32`.
- Both bitmaps are LSB-first: bit 0 is the lowest bit of the first byte.
  The inode bitmap bit is the inode number (root = 0), the data bitmap bit is
  the data-area-relative block number.
- `indirect1` holds 128 u32 data block ids; `indirect2` holds 128 u32 ids of
  indirect1 blocks, so a file can reach 28 + 128 + 128*128 blocks.

## Writing

- Files and directories only; easy-fs has no device nodes, symlinks, fifos,
  permissions or timestamps in this model (directories are reported as 0755
  and files as 0644).
- Names are at most 27 bytes (28-byte field with a terminating NUL).
- Inode numbers are assigned in directory order: root 0, then 1, 2, ...
  (`efs.inode-bitmap` sets the bitmap size, default 1 block = 4096 inodes).
- Data blocks are allocated sequentially from relative block 0; the indirect
  blocks are ordinary data-area blocks allocated when needed. The writer
  follows the easy-fs allocation order used by `DiskInode::increase_size`.
- The image size comes from `Fs.FsSize` (`fs-size`) or defaults to 4096 blocks
  (2 MiB).

```yaml
schema: 1
format: efs
size: 2M
options: { fs-size: 2M, inode-bitmap: 1 }
content: { dir: rootfs }
```

```text
load disk.efs
set ramfs efs.inode-bitmap 1
store fresh.efs ramfs efs
```

## Verification

- Round-trip tests cover nested directories, an empty file, a 27-character
  name, a 20000-byte file (direct + indirect1) and a 100000-byte file
  (indirect2 plus inner blocks); an empty volume checks the bitmap bytes and
  superblock counters.
- A CLI-built 2 MiB image passed an independent Python checker: superblock and
  area arithmetic (`1 + inode_map + inode_area + data_map + data_area == total`,
  `inode_area == inode_map * 1024`), 128-byte inode slots starting at inode 0,
  directory entries without `.`/`..`, direct/indirect1/indirect2 block mapping
  without double allocation, both bitmaps exactly matching the used inodes and
  data blocks (including the zero tail), and SHA-256 of every file against the
  source directory.
- There is no OS-hosted easy-fs formatter on Windows, so the writer relies on
  the format definition (`easy-fs/src/layout.rs`, `bitmap.rs`, `efs.rs`,
  `vfs.rs`) and the independent checker.

## Limitations

- 27-byte names, no permissions, no symlinks, no device nodes.
- At most 28 + 128 + 128*128 data blocks per file (about 8 MiB with 512-byte
  blocks) and at most `inode_bitmap_blocks * 4096` inodes.
- The reader validates the inode area as `inode_map * 1024` blocks (128-byte
  inodes); a different `sizeof(DiskInode)` would not decode.
