# ucore SFS

The Simple FS from the Tsinghua ucore OS labs is read and written (`fs.sfs`,
aliases `ucore`, `ucore-sfs`, `simple-fs`).

> Not to be confused with the Amiga Smart File System (SFS\0/SFS\2), which
> uses plugins `fs.amiga-sfs` and `fs.sfs2`; see [amiga-sfs.md](amiga-sfs.md).

## On-disk layout

- Blocks are 4096 bytes.
- Block 0 is the superblock: magic `0x2F8DBE2A`, total block count, free block
  count and a 31-character information string.
- Block 1 is the root inode. Inode numbers are **block numbers**: an inode's
  64-byte structure lives at the start of its block, so the root inode is ino 1.
- Block 2 starts the block free map (`ceil(blocks / 32768)` blocks). Bits are
  LSB-first and inverted compared to the other filesystems here: **0 means
  used, 1 means free**.
- The inode layout is a 32-bit size, a 16-bit type (1 file, 2 directory,
  3 symlink), a 16-bit link count, a 32-bit data block count, 12 direct u32
  block numbers and one indirect u32 block (1024 entries), i.e. a file can
  hold 12 + 1024 blocks (about 4 MiB).
- Directories use one whole block per entry: a u32 inode and a 256-byte
  NUL-padded name (the kernel reads 260 bytes per entry). Every directory
  starts with `.` and `..`; the directory `size` is `entries * 256` and its
  `blocks` is the number of entries, so an inode with more than 12 entries gets
  an indirect block of entry blocks.
- The `..` of the root points to the root itself.

## Writing

- Files, directories and symlinks. There are no device nodes, fifos, sockets,
  permissions or timestamps in this model; directories are reported as 0755,
  files as 0644 and links as 0777.
- Names are at most 255 bytes.
- Inode and data blocks are allocated sequentially after the metadata; an
  inode's block number becomes its inode number. Link counts follow ucore:
  directories get `2 + subdirectories`, files and symlinks get 1.
- The indirect block is allocated when the 13th data block (or the 13th
  directory entry) is needed; it is an ordinary block of the volume.
- `sfs.info` sets the information string (up to 31 bytes, default
  `simple file system`). The image size comes from `Fs.FsSize` (`fs-size`) or
  defaults to 1024 blocks (4 MiB).

```yaml
schema: 1
format: sfs
size: 4M
options: { fs-size: 4M, info: "simple file system" }
content: { dir: rootfs }
```

```text
load sfs.img
set ramfs sfs.info MYVOL
store fresh.img ramfs sfs
```

## Verification

- Round-trip tests cover nested directories, an empty file, a 255-character
  name, a symlink, a directory with 15 entries (needs the directory indirect
  block), a 50000-byte file (13 blocks) and a 200000-byte file (49 blocks).
- An empty volume checks the root inode (type 2, nlink 2, 2 blocks, size 512)
  and the free map bytes.
- A CLI-built 4 MiB image passed an independent Python checker: superblock and
  free-map block count, root inode in block 1, inode slot addressing (inode
  number = block number), directory entries with `.`/`..` and
  `size == blocks * 256`, link counts, direct/indirect block mapping without
  double allocation, the inverted free map (used = 0, free = 1, zero tail),
  `unused_blocks`, and SHA-256 of every file against the source directory.
- There is no ucore `mksfs` build on Windows (it needs POSIX `opendir`/`lstat`
  and a 64-bit `ino_t`), so the writer relies on the format definition
  (`kern/fs/sfs/sfs.h`, `sfs_inode.c`, `tools/mksfs.c`) and the checker.

## Limitations

- One indirect block per inode (12 + 1024 data blocks); the commented-out
  double indirect block is not written.
- Fixed 4096-byte blocks; no device nodes or permissions.
- Free map bits beyond the volume stay 0 ("used") like `mksfs`.
