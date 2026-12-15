# xv6 filesystem (MIT)

The xv6 teaching filesystem from MIT 6.1810 is read and written
(`fs.xv6`, aliases `xv6-riscv`, `xv6-public`). Both block layouts are
supported: 1024-byte blocks (xv6-riscv) and 512-byte blocks (xv6-public).

## On-disk layout

- Block 0 is the boot block; block 1 holds the superblock
  (`struct superblock`): magic `0x10203040`, total size in blocks, data block
  count, inode count, log block count and the log, inode and bitmap start
  blocks.
- Layout: boot, superblock, `nlog` log blocks, inode blocks, allocation bitmap,
  data blocks. mkfs uses `NINODES 200`, `LOGBLOCKS 30` (31 log blocks including
  the header) and `FSSIZE 2000`, giving `ninodeblocks = 200 / IPB + 1`,
  `nbitmap = FSSIZE / BPB + 1` and `nmeta = 2 + nlog + ninodeblocks + nbitmap`.
- Inodes are 64 bytes: `type` (1 directory, 2 file, 3 device), `major`,
  `minor`, `nlink`, a 32-bit size and 12 direct plus one indirect block
  address (an indirect block holds `BSIZE / 4` entries). The inode slot is
  `inum % IPB`, so slot 0 of the first inode block is unused, exactly as in
  xv6.
- Directories are arrays of 16-byte entries: a 16-bit inode number and a
  14-byte name; `.` and `..` come first.
- The allocation bitmap has one bit per block, LSB first, and a set bit means
  the block is in use.
- The log blocks are zeroed: the image is clean, there is nothing to replay.

## Writing

- Files, directories and device nodes. There are no permissions, symlinks,
  fifos or sockets in xv6; the reader reports directories as 0755 and files as
  0644.
- Names are at most 14 bytes. Inode numbers are assigned in directory order
  starting at 1 (root) and must stay below `xv6.inodes`.
- The writer follows mkfs: data blocks are allocated sequentially from the
  first data block, the indirect block is allocated when the 13th block of a
  file is needed (before that data block, as mkfs does), and the root
  directory size is rounded up to a whole block.
- Building the same file set as `mkfs` produces a **byte-identical** image
  (the fixture test compares 2 MiB directly).

Options (`set ramfs xv6.<name> <value>`):

| Option | Values | Default |
|---|---|---|
| `bsize` | `512`, `1024` | `1024` |
| `inodes` | inode count | `200` |
| `log` | log blocks (30 data + header) | `31` |

The image size comes from `Fs.FsSize` (`fs-size` in a layout) or defaults to
2000 blocks (the mkfs default), so a 1024-byte-block image is 2 MiB.

```yaml
schema: 1
format: xv6
size: 2M
options: { fs-size: 2M, bsize: 1024, inodes: 200, log: 31 }
content: { dir: rootfs }
```

```text
load fs.img
set ramfs xv6.inodes 400
store fresh.img ramfs xv6
```

## Verification

- `Xv6Tests` reads the committed `fs.img.gz` fixture produced by the real
  `mkfs/mkfs.c`, and rebuilding it from its own tree compares the full 2 MiB
  image **byte for byte**.
- Round-trip tests cover a nested directory, an empty file, a 14-character
  name, a device node and a 20000-byte file (direct plus the indirect block);
  a 512-byte-block volume with a 50000-byte file covers the xv6-public layout.
- An independent Python checker ran on a CLI-built 2 MiB image and on the mkfs
  fixture: superblock consistency (`size - nblocks == nmeta`,
  `bmapstart == inodestart + inodes/IPB + 1`), inode slot addressing, the
  bitmap (metadata plus exactly the referenced blocks), directory entries and
  `.`/`..`, direct and indirect block mapping without double allocation, the
  root directory size being block aligned, and SHA-256 of every file against
  the source directory.
- The mkfs oracle was built on Windows/MinGW (patched `O_BINARY`,
  `memset`/`memmove`/`strchr`), so reference images can be regenerated at any
  time.

## Limitations

- 14-byte names, no permissions, no symlinks and no resource forks.
- Files are limited to 12 direct plus one indirect block (268 blocks with
  1024-byte blocks, 140 with 512-byte blocks).
- At most `inodes - 1` entries (199 with the default 200).
