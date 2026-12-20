# Be File System (BeOS / Haiku BFS)

BFS is read and written by the `NyaFsBfs` plugin (`fs.bfs`, aliases `beos-bfs`,
`haiku-bfs`, `befs`).

- Little-endian BFS1 volumes with 1024, 2048, 4096 or 8192 byte blocks/inodes.
- The superblock lives at byte offset 512; the journal starts right after the
  allocation bitmaps.
- Directories are B+trees stored in an inode's data stream, including `.` and
  `..` entries. Internal nodes store the maximum key of each child and the
  rightmost child in `overflow_link`; leaf values are inode block numbers.
- Files use 12 direct `block_run`s, indirect pointer blocks (up to 4 blocks)
  and the double-indirect tree (top run length 1..4 blocks).
- Symlinks shorter than 144 bytes are stored in the inode union; longer targets
  use the data stream.
- Attributes are read from `small_data` and from external attribute inodes
  (attribute directory B+tree + value files). The writer puts an attribute in
  `small_data` when it fits and otherwise creates the external attribute inode
  structures.
- Owner/group/mode and create/modify timestamps are preserved. FIFO, socket,
  character and block nodes are represented by their mode bits; character and
  block device numbers are stored in the `etc` inode field as
  `(major << 16) | minor` (a NyaImageTool extension; Haiku ignores `etc`).

See `Plugins/NyaFsBfs/FORMAT.md` for the byte-level layout and
`Plugins/NyaFsBfs/README.md` for options and limitations.

## Writing

Options (`set ramfs bfs.<name> <value>`):

- `bfs.block-size` — `1024`, `2048` (default), `4096`, `8192`;
- `bfs.name` — volume label (up to 31 bytes, default `NyaBFS`);
- `bfs.max-run-blocks` — maximum blocks per data run (0 = coalesce; useful for
  forcing indirect/double-indirect streams on small test volumes).

The image size is taken from `FsSize` (`fs-size` / layout) or estimated from the
content plus slack when unset. The journal is written clean and zeroed;
`indices` is left empty (Haiku mounts such volumes with query support off).
Only little-endian volumes are written.

## Verification

- `NyaFsTests/BfsTests.cs` covers the plugin detector, writer round-trips for
  all block sizes, multi-level B+trees (200 files), short/long symlinks, empty
  files, Unicode and long names, device/FIFO/socket nodes, small and external
  attributes, create/modify times, double-indirect files and a multi-allocation
  group volume with a 9 MiB file.
- The reader was validated against a real Haiku R1 alpha4 anyboot image BFS
  partition (728 760 320 bytes, 2048-byte blocks): root entries
  (`apps`, `common`, `develop`, `home`, `optional`, `system`), a 1280-entry
  multi-level directory, a 24 919 749-byte ELF file, short symlinks, root
  `be:volume_id`, `BEOS:TYPE`, and external attributes (`BEOS:FILE_TYPES`,
  `BEOS:ICON`, ...). Set `NYAIMAGETOOL_BFS_IMAGE` to a raw BFS partition to run
  the conditional `RealHaikuImage_ReadsSelectedEntries` test.
- An independent Python checker parsed generated images from scratch and
  verified the superblock, allocation-group bitmaps (reserved blocks, no double
  allocation, no leaked used blocks, bitmap count equals `used_blocks`), B+tree
  ordering/links/key bounds, inode fields, data-stream pointer structures,
  attributes, symlinks, devices and file contents.
