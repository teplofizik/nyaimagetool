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
  all block sizes, multi-level B+trees (200 files and 2500 files / 3 levels),
  short/long symlinks, empty files, Unicode and long names, device/FIFO/socket
  nodes, small and external attributes, create/modify times, double-indirect
  files and a multi-allocation group volume with a 9 MiB file.
- Committed real fixture `NyaFsTests/Fixtures/bfs/bfs_tools_sample.img.gz`
  (8 MiB, created with Haiku's own `bfs_shell --initialize` + `mkdir`/`cp`/
  `ln`/`chmod`): read by `Reader_Reads_HaikuBfsShellFixture` (label `TESTFIX`,
  6 root entries, nested directory, 9000-byte file, empty file, mode 0640,
  short and long symlinks, timestamps).
- The reader was also validated against a real Haiku R1 alpha4 anyboot image
  BFS partition (728 760 320 bytes, 2048-byte blocks): root entries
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
- Haiku `bfs_shell`/`checkfs` (compiled in WSL from the Haiku sources: sparse
  checkout of `src/tools/bfs_shell`, `src/tools/fs_shell`,
  `src/add-ons/kernel/file_systems/bfs`, `headers` + `src/build/libroot`) mounted
  the generated images and reported clean volumes:
  - 5 MiB / 1024-byte blocks: 216 nodes checked, `0 blocks not allocated`,
    `0 blocks already set`, `0 blocks could be freed`, 512 indirect runs in 4
    array blocks and 245 double-indirect runs; `ls` of the 200-file directory
    and `cat` of `hello.txt` matched; the long symlink target and all node types
    were visible;
  - 12 MiB / two allocation groups: 2 nodes checked, clean (`direct block runs
    3 (9440256)` for the 9 MiB file);
  - the committed `bfs_shell` fixture is itself produced by the same tool.
