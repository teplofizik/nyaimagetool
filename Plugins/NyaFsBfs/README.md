# NyaFsBfs

Be File System (BeOS / Haiku BFS) reader and writer.

## Plugin

`fs.bfs` (aliases `beos-bfs`, `haiku-bfs`, `befs`), read/write.

- Little-endian BFS volumes with 1, 2, 4 or 8 KiB blocks/inodes.
- B+tree directories, short and long symlinks, FIFO/socket/char/block nodes,
  owner/group/mode and create/modify timestamps.
- BeOS/Haiku attributes: `small_data` entries in the inode and external attribute
  inodes (attribute directory + B+tree + value files).
- Data streams: 12 direct runs, indirect pointer blocks (up to 4 blocks) and the
  double-indirect tree.

## Options

`set ramfs bfs.<name> <value>`:

| Option | Values | Default | Meaning |
|---|---|---|---|
| `block-size` | `1024`, `2048`, `4096`, `8192` | `2048` | BFS block and inode size |
| `name` | text, <= 31 bytes | `NyaBFS` | Volume label |
| `max-run-blocks` | integer, `0` = unlimited | `0` | Split file data runs (testing/fragmentation; exercises indirect/double-indirect) |

The image size comes from `FsSize` (`fs-size` in a layout) or, when unset, from
the content plus 4 MiB of slack rounded to the block size.

## Limitations

- Only the little-endian BFS variant is read/written (PPC big-endian volumes are
  not supported).
- Journal replay is not implemented (the writer emits a clean, zeroed journal);
  a dirty volume is read as-is and reported through `IsComplete` when streams or
  trees are inconsistent.
- Standard indices (`indices` tree) are not created by the writer; Haiku mounts
  such volumes with query support disabled. Existing indices are ignored by the
  reader.
- Hard links are written as ordinary duplicate files (the universal model does
  not preserve BFS inode identities).
- Character/block device numbers are stored in the inode `etc` field as
  `(major << 16) | minor`; Haiku's BFS driver ignores `etc`, so this is a
  NyaImageTool round-trip extension.
- The writer builds the image in memory and is therefore bounded by `byte[]`
  (2 GiB).

## Usage

```text
load haiku.img
ls /
cat /etc/passwd

load rootfs.bfs
store fresh.bfs ramfs bfs
set ramfs bfs.block-size 1024
set ramfs bfs.name TESTVOL
store fresh.bfs ramfs bfs
```

## Verification

- Reader: checked against a real Haiku R1 alpha4 anyboot BFS partition
  (728 760 320 bytes, 2048-byte blocks): superblock, root directory, large
  multi-level `/common/documentation/man/man3` directory (1280 entries),
  `/common/lib/libwebcore.so` (24 919 749 bytes), short symlinks, small and
  external attributes (`BEOS:TYPE`, `BEOS:ICON`, `BEOS:FILE_TYPES`) and root
  `be:volume_id`. Set `NYAIMAGETOOL_BFS_IMAGE` to a raw BFS partition to run the
  conditional `RealHaikuImage_ReadsSelectedEntries` test.
- Writer: `BfsTests` round-trips nested directories, a 200-entry multi-level
  B+tree, short/long symlinks, an empty file, Unicode and 200-byte names,
  character/block/FIFO/socket nodes, small and external attributes, all
  supported block sizes, double indirection and a multi-allocation-group image.
- An independent Python checker parsed a generated image from scratch and
  verified superblock geometry, bitmap bits versus referenced blocks (no double
  allocation, no leaked used blocks, reserved area marked), B+tree ordering,
  links and key bounds, inode fields, data stream ranges, attributes, and all
  file contents (including a 3 MiB double-indirect file and a 9 MiB two-AG
  file).

## Reference

- Haiku BFS sources (`src/add-ons/kernel/file_systems/bfs`),
  https://github.com/haiku/haiku — MIT licence.

See `FORMAT.md` for the on-disk layout.
