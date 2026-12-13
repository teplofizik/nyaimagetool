# HFS (Mac OS Standard) filesystem

HFS classic, the flat 1985 Macintosh filesystem, is read and written
(`fs.hfs`, aliases `hfs-classic`, `macos-standard`). HFS+ / HFSX volumes are handled by the separate
s.hfsplus plugin (docs/hfsplus.md).

## On-disk layout

- 512-byte sectors. The Master Directory Block (MDB) is at offset 1024, and an
  alternate MDB is written in the last-but-one 512-byte sector.
- The volume bitmap starts at sector `drVBMSt` (3) and has one bit per
  allocation block, most significant bit first.
- Allocation blocks (`drAlBlkSiz`, `drAlBlSt`) hold the volume bitmap,
  the B-trees and all file data. HFS extents store 16-bit allocation block
  numbers, so a volume has at most 65535 allocation blocks; the writer grows
  the allocation block size (a power of two, at least 512) until the volume
  fits.
- The catalog B-tree (CNID 4) is referenced by `drCTExtRec`/`drCTFlSize`. Keys
  are `(parentID, name)` with a one-byte key length and a reserved byte:
  `[keyLen][reserved][parentID u32][nameLen u8][name]`. Records:
  - `0x01` folder: flags, valence, folder CNID, dates, Finder DInfo/DXInfo;
  - `0x02` file: finder info, CNID, logical/physical lengths, dates, first
    three data-fork extents;
  - `0x03`/`0x04` folder/file thread: parent CNID and name (needed for
    lookup by CNID on a real Mac).
- The extents overflow B-tree (CNID 3) is referenced by
  `drXTExtRec`/`drXTFlSize`; the writer emits an empty tree (header node only)
  because one fork always fits in a single extent.
- B-tree nodes are 512 bytes: 14-byte descriptor (`flink`, `blink`, kind,
  height, record count), records from offset 14, and a big-endian offset table
  growing down from the end of the node. Node 0 is the header node with the
  B-tree header record, a 128-byte user record and the node map record. Index
  nodes use the maximum key length (37 bytes for the catalog) zero-padded, as
  `mkfs`/`hformat` do.

## Writing

- CNIDs: the root folder is 2, user entries start at 16. Folders and files get
  a record plus a thread record.
- The catalog tree is packed into 512-byte nodes; when more than one leaf is
  needed, index nodes are built with each entry keyed by the first key of its
  child (and so on for higher levels).
- Forks are allocated sequentially, so every file has exactly one extent
  (`ExtRec`). Empty files have no extent and length 0.
- Allocation block size is chosen automatically; the catalog and extents trees
  are allocated before file data (the extents tree last).
- Files and folders only. HFS classic has no symlinks, device nodes, fifos or
  sockets, and no POSIX permissions; the reader reports folders as 0755 and
  files as 0644.
- Names are at most 31 bytes. Names are stored as the UTF-8 bytes of the
  universal filename; HFS itself uses MacRoman, so non-ASCII names read back
  as Latin-1 characters.
- `hfs.name` sets the volume name (up to 27 bytes, default `NYAHFS`).
- The image size comes from `Fs.FsSize` (`fs-size` in a layout) or from the
  content plus one MiB of slack, rounded up to a MiB.

```yaml
schema: 1
format: hfs
size: 4M
options: { fs-size: 4M, name: "MYVOL" }
content: { dir: rootfs }
```

```text
load archive.hfs
set ramfs hfs.name NEWVOL
store fresh.hfs ramfs hfs
```

## Limitations

- No resource forks, no Finder metadata (file/folder Finder info is zeroed),
  no volumes larger than 65535 allocation blocks.
- The catalog tree must fit into a single node map record (at most 2064
  nodes), i.e. up to roughly 1400 catalog records.
- Names are stored as UTF-8 bytes rather than MacRoman.
- Not an HFS+ writer; HFS+ volumes (`H+`, `HX`) are rejected by the reader.

## Verification

- `HfsTests` reads the committed `hfs_sample.img.gz` fixture (4 MiB, made by
  `hformat`/`hfsutils`-style tools) and rebuilds it from its own tree: all
  entries, nested folders and file contents compare equal.
- A written 4 MiB volume has the same geometry as `hformat` produces: bitmap at
  sector 3, allocation from sector 5, 8185 allocation blocks of 512 bytes.
- The round-trip test covers nested folders, empty files, a 31-character name
  and a 40000-byte file; the catalog is split across several leaves with index
  nodes (depth 2) and the reader walks them all.
- A 64 MiB volume switches to 2048-byte allocation blocks, keeps the block count
  below 65536 and round-trips a 100000-byte file.
- An independent Python checker ran on the 4 MiB and 64 MiB images produced by
  the CLI `build` path: MDB and alternate MDB equality, bitmap versus the
  extents referenced by the trees and files (no double allocation), B-tree
  header/map, strictly increasing unique keys, index keys equal to the first
  key of each child, folder/file threads matching parent and name, extent
  bounds, `drFreeBks`, and SHA-256 of the file contents against the source
  directory.
Manual reference generation and verification commands: [oracles.md](oracles.md).
