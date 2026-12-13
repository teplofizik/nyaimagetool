# Minix filesystem (v1/v2/v3)

Minix v1, v2 and v3 are read and written (`fs.minix`, aliases `minix1`,
`minix2`, `minix3`). The on-disk layout is the classic one shared by all three
versions:

- 1 KiB blocks;
- block 0 is reserved (boot), the 1 KiB superblock starts at byte 1024;
- blocks `2..2+imap-1` hold the inode bitmap, the next `zmap` blocks the zone
  bitmap, then the inode table, then the data zones (`s_firstdatazone`);
- the bitmap bits are numbered from 1 for the first inode/zone, bit 0 is
  reserved and the bits past the last inode/zone stay set;
- directories are arrays of fixed-size entries: `u16` inode + name for
  v1/v2 (`14` or `30` characters, entry 16 or 32 bytes) or `u32` inode + name
  for v3 (60 characters, entry 64 bytes), `.` and `..` first;
- files use 7 direct zone pointers plus single, double and (v2/v3) triple
  indirection; symlinks are ordinary files holding the target path; character
  and block devices keep `(major << 8) | minor` in the first zone.

| | v1 | v2 | v3 |
|---|---|---|---|
| magic (`s_magic`) | `0x137F` / `0x138F` | `0x2468` / `0x2478` | `0x4D5A` |
| inode size | 32 | 64 | 64 |
| zone pointer | 16-bit | 32-bit | 32-bit |
| name length | 14 / 30 | 14 / 30 | 60 |
| maximum zones | 65535 | 32-bit | 32-bit |

The magic selects the name length: `14` for the first and `30` for the second
value of each pair.

## Writing

The writer follows `mkfs.minix` so a freshly built image has the same geometry
as a mkfs image of the same size:

- `ninodes` = blocks / 3 for small volumes, blocks / 8 above 512K blocks and
  blocks / 16 above 2G blocks, rounded up to a whole inode block
  (32 inodes per block for v1, 16 for v2/v3);
- `imap = UPPER(ninodes + 1, 8192)`;
- `zmap = UPPER(blocks - (1 + imap + inode_blocks), 8193)`;
- `firstdatazone = 2 + imap + zmap + inode_blocks`;
- `s_state` is `MINIX_VALID_FS`, `s_max_size` is the v1 formula or
  `0x7FFFFFFF` for v2/v3 (v1 stores `s_nzones`, v2 stores `s_zones` and leaves
  `s_nzones` zero, v3 stores `s_zones` and the block size).

Zones are allocated sequentially from `firstdatazone`: the root directory
first, then the tree in directory order, followed by the indirect blocks.
Directory data and file data are written before the superblock, bitmaps and
inode table.

Options (`set ramfs minix.<name> <value>`):

| Option | Values | Default |
|---|---|---|
| `version` | `1`, `2`, `3` | `3` |
| `names` | `14`, `30` (v1/v2), `60` (v3) | `30` / `60` |
| `inodes` | inode count, `0` = mkfs default | `0` |

The image size comes from `Fs.FsSize` (`fs-size` in a layout) or, when unset,
from the content plus one MiB of slack rounded up to a MiB. v1 is limited to
65535 blocks (64 MiB) because zones are 16-bit; v1 stores `gid` in one byte, so
gid must fit in 8 bits there (v2/v3 use 16 bits for uid and gid).

```text
mkimage minix minix.yaml
store out.img ramfs minix
```

`store` also accepts the version through `set`:

```text
load rootfs.minix
set ramfs minix.version 1
store fresh.minix ramfs minix
```

## Limitations

- Only 1 KiB blocks are written. The reader also accepts v3 images with 2 or
  4 KiB blocks (the block size is read from the v3 superblock).
- v1 cannot address more than 65535 zones; the builder never writes
  `s_log_zone_size != 0`.
- The writer builds the image in memory, so the volume must fit in a byte
  array (the reader has the same limit for Minix).
- The independent checker in the test notes maps every zone exactly once and
  verifies the bitmaps, so a double allocation or a leaked zone fails loudly.
- Hard links are not represented by the universal filesystem model: each
  directory entry becomes its own inode.

## Verification

- `MinixTests` reads the five committed fixtures (`minix_v1_sample.img.gz`,
  `minix_v1_30_sample.img.gz`, `minix_v2_sample.img.gz`,
  `minix_v2_30_sample.img.gz`, `minix_v3_sample.img.gz`, each 4 MiB and made by
  `mkfs.minix`): root entries, nested directory, symlink and long names.
- An empty filesystem written by the builder has a superblock **byte-identical**
  to the mkfs fixture, and its `.`/`..` directory entries are byte-identical
  too; the geometry (`ninodes`, `imap`, `zmap`, `firstdatazone`, `max_size`,
  magic) matches for all five variants.
- The round-trip test writes a tree with a nested directory, symlink, empty
  file, character device (major/minor), 14/30/60-character name and a 520 KiB
  file (single and double indirection), then compares contents, uid/gid, mode,
  device numbers and the bitmap bits.
- Rebuilding each real fixture from the files the reader returns produces the
  same tree and contents.
- The CLI `build` path was checked with an independent Python checker on all
  five variants: superblock geometry, inode bitmap versus `nlink`, zone bitmap
  versus referenced zones (no double allocation, padding bits set), `.`/`..`
  and directory links, `nlink = 2 + subdirs`, and the file SHA-256 values
  against the source directory.
Manual reference generation and verification commands: [oracles.md](oracles.md).
