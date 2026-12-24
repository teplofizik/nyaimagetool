# BFS on-disk format

Be File System (BFS1), as used by BeOS and Haiku. All integers are little-endian
on x86 Haiku; structures below follow `bfs.h` / `BPlusTree.h` from Haiku.

## Superblock

Located at byte offset **512** (not at block 1; block 0 is boot + superblock).
`block_size == inode_size` and is one of 1024, 2048, 4096, 8192.

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0x00 | 32 | volume name (NUL-padded) |
| 0x20 | 4 | `magic1` = `0x42465331` (`BFS1`) |
| 0x24 | 4 | `fs_byte_order` = `0x42494745` (`BIGE`) |
| 0x28 | 4 | `block_size` |
| 0x2C | 4 | `block_shift` (`1 << shift == block_size`) |
| 0x30 | 8 | `num_blocks` |
| 0x38 | 8 | `used_blocks` |
| 0x40 | 4 | `inode_size` (equals block_size) |
| 0x44 | 4 | `magic2` = `0xdd121031` |
| 0x48 | 4 | `blocks_per_ag` (bitmap blocks per allocation group) |
| 0x4C | 4 | `ag_shift` (1..16; allocation group = `1 << ag_shift` blocks) |
| 0x50 | 4 | `num_ags` = ceil(num_blocks / 2^ag_shift) |
| 0x54 | 4 | `flags` (`CLEN` clean = `0x434c454e`, `DIRT`) |
| 0x58 | 8 | `log_blocks` (`block_run`) |
| 0x60 | 8 | `log_start` |
| 0x68 | 8 | `log_end` |
| 0x70 | 4 | `magic3` = `0x15b6830e` |
| 0x74 | 8 | `root_dir` (`block_run` of root inode) |
| 0x7C | 8 | `indices` (`block_run` of indices root, may be zero) |

### block_run

8 bytes packed: `int32 allocation_group`, `uint16 start`, `uint16 length`.
Physical block = `(allocation_group << ag_shift) | start`. A run cannot cross an
allocation group boundary; length is 1..65535.

### Allocation bitmaps and journal

Blocks `1 .. num_bitmap_blocks-1` (where `num_bitmap_blocks =
ceil(num_blocks / (block_size*8))`) hold allocation bitmaps. Allocation group
`g` owns `blocks_per_ag` bitmap blocks starting at physical block
`1 + g * blocks_per_ag`; only the bitmap blocks needed by the volume are
present. Within a bitmap block bit `(offset_in_group % (block_size*8))` is
LSB-first in byte order; `1` = used. The journal starts at block
`num_bitmap_blocks + 1` (`CalculateLogSize`: 512 blocks for <= 20480 data
blocks, 2048 normal, 4096 for volumes > 1 GiB). Blocks `0 .. log_end-1` are
reserved/used. A clean volume has `flags=CLEN` and `log_start == log_end`.

Geometry in `disk_super_block::Initialize`:

```
bitsPerBlock = blockSize * 8
bitmapBlocks = ceil(numBlocks / bitsPerBlock)
bitmapBlocksPerGroup = 1; groupShift = 13
for (i = 8192; i < bitsPerBlock; i *= 2) groupShift++;
while (ceil(bitmapBlocks / bitmapBlocksPerGroup) > 56) {
    if (groupShift == 16) break;
    groupShift++; bitmapBlocksPerGroup *= 2;
}
```

## Inode

One inode per block; `inode_num` is a `block_run` of length 1 pointing at its
own block. Offset 0 is relative to the block start.

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0x00 | 4 | `magic1` = `0x3bbe0ad9` |
| 0x04 | 8 | `inode_num` (`block_run`) |
| 0x0C | 4 | `uid` |
| 0x10 | 4 | `gid` |
| 0x14 | 4 | `mode` (BeOS/Haiku extended bits, see below) |
| 0x18 | 4 | `flags` (`IN_USE=1`, `DELETED=0x10`, `LONG_SYMLINK=0x40`) |
| 0x1C | 8 | `create_time` |
| 0x24 | 8 | `last_modified_time` |
| 0x2C | 8 | `parent` (`block_run`) |
| 0x34 | 8 | `attributes` (`block_run` of attribute directory inode or zero) |
| 0x3C | 4 | `type` (attribute type code) |
| 0x40 | 4 | `inode_size` (== block_size) |
| 0x44 | 4 | `etc` (NyaImageTool: device `(major<<16)|minor`) |
| 0x48 | 144 | union: `data_stream` or `short_symlink[144]` |
| 0xD8 | 8 | `status_change_time` |
| 0xE0 | 8 | `pad[2]` |
| 0xE8 | .. | `small_data` entries |

Mode bits (octal in Haiku sources): `S_IFMT 0170000`, `S_IFDIR 040000`,
`S_IFREG 0100000`, `S_IFLNK 0120000`, `S_IFCHR 020000`, `S_IFBLK 060000`,
`S_IFIFO 010000`, `S_IFSOCK 0140000`; extended types `S_ATTR_DIR 01000000000`,
`S_ATTR 02000000000`, `S_INDEX_DIR 04000000000`; `S_STR_INDEX 00100000000`
(directories set it to select string keys). Regular directories have `S_IFDIR`
and no extended-type bits.

Timestamps are `(seconds << 16) | unique_nsecs`; nanosecond part is
`(value & 0xFFF0) << 14` unless `(value & 0xF000) == 0xF000` (then 0).

## data_stream (offset 0x48, 144 bytes)

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0x00 | 96 | 12 direct `block_run`s |
| 0x60 | 8 | `max_direct_range` (bytes) |
| 0x68 | 8 | `indirect` (`block_run` of pointer blocks, up to 4 blocks) |
| 0x70 | 8 | `max_indirect_range` (bytes, including direct + indirect data) |
| 0x78 | 8 | `double_indirect` (`block_run`, length 1..4) |
| 0x80 | 8 | `max_double_indirect_range` |
| 0x88 | 8 | `size` (logical file size) |

- Indirect pointer block: array of `block_size / 8` `block_run`s, zero entry
  terminates that pointer block.
- Double indirect: top run of `L = (block_size > 4096 ? 1 : 4096/block_size)`
  blocks, each holding `block_size/8` runs pointing to second-level arrays of
  exactly `L` blocks; each second-level array holds `L * block_size/8` runs;
  each final data run has exactly `L` blocks.
- Short symlinks (`target.Length < 144`) live in the union; long symlinks set
  `LONG_SYMLINK` and store the target in the data stream.

## small_data

Packed list starting at offset 232, terminated by `name_size == 0`:

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0 | 4 | `type` |
| 4 | 2 | `name_size` |
| 6 | 2 | `data_size` |
| 8 | `name_size` | name bytes |
| +3 | 3 | zero padding |
| data | `data_size` | value |
| +1 | 1 | zero terminator byte |

Total entry size = `8 + name_size + 3 + data_size + 1`. The filename is stored
as type `CSTR` (`0x43535452`), name byte `0x13`, data = UTF-8 name (no NUL).
Attributes are `name -> value`; if one does not fit the inode, the inode's
`attributes` points to an attribute-directory inode (mode `S_ATTR_DIR |
S_STR_INDEX | S_IFDIR`), whose B+tree maps attribute names to attribute-file
inodes (mode `S_ATTR | S_IFREG`, `type` = attribute type, data stream = value).

## B+tree (directory streams)

Tree file is a normal data stream. Header at offset 0, nodes of 1024 bytes;
node 0 starts at offset 1024. Header: `magic 0x69f6c2e8`, `node_size`,
`max_number_of_levels` (1 = only leaf), `data_type` (0 = string), `root_node`
offset, `free_node=-1`, `maximum_size` (= stream size).

Node (1024 bytes): `left_link`, `right_link`, `overflow_link` (int64 each),
`all_key_count` u16, `all_key_length` u16, concatenated key bytes, padding to
8-byte boundary, cumulative u16 key end offsets, then `int64` values.
- Leaf: `overflow_link == -1`; values are inode block numbers.
- Internal: values[0..n-1] point to children bounded by keys[i] (the maximum
  key of that child); `overflow_link` points to the rightmost child whose keys
  are greater than the last key; all children at one level are chained by
  left/right links.
- Regular directories include `"."` (own inode) and `".."` (parent inode).
  Attribute directories have no `.`/`..` entries.

## Journal

The journal is a contiguous run of `log_blocks.length` blocks at
`ToBlock(log_blocks)`. `log_start`/`log_end` are logical positions whose value
modulo `log_size` selects a ring position. A clean volume has `flags = 'CLEN'`
and `log_start == log_end`; `flags = 'DIRT'` (or differing pointers) means the
log is pending.

Each log entry is one `run_array` block followed by the data blocks for its
runs, in run order. The `run_array` block contains (little-endian):

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0 | 4 | `count` (number of runs, 1..126) |
| 4 | 4 | `max_runs` stored as `min((block_size - 8) / 8, 127)` |
| 8 | count*8 | `block_run` entries (alloc AG, start, length) |

`replay` walks `cur = log_start % log_size` until it equals
`log_end % log_size`: read the array at `cur`, copy `sum(run.length)` blocks
sequentially from `(cur + 1)` wrapping at `log_size` to the run target blocks,
then advance `cur = (cur + 1 + sum(length)) % log_size`. A logged block targeting
block 0 must contain a valid superblock. Haiku's `Journal::ReplayLog` is the
reference implementation (`src/add-ons/kernel/file_systems/bfs/Journal.cpp`).

## Haiku package (.hpkg)

Big-endian format 2.1. Header (80 bytes, offsets):

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0x00 | 4 | magic `"hpkg"` |
| 0x04 | 2 | `header_size` (80) |
| 0x06 | 2 | `version` (2) |
| 0x08 | 8 | `total_size` (header_size + compressed heap size) |
| 0x10 | 2 | `minor_version` (1) |
| 0x12 | 2 | `heap_compression` (0 none, 1 zlib, 2 zstd) |
| 0x14 | 4 | `heap_chunk_size` (65536) |
| 0x18 | 8 | `heap_size_compressed` |
| 0x20 | 8 | `heap_size_uncompressed` |
| 0x28 | 4 | `attributes_length` |
| 0x2C | 4 | `attributes_strings_length` |
| 0x30 | 4 | `attributes_strings_count` |
| 0x34 | 4 | reserved |
| 0x38 | 8 | `toc_length` |
| 0x40 | 8 | `toc_strings_length` |
| 0x48 | 8 | `toc_strings_count` |

Heap: compressed bytes after the header. Chunks are `heap_chunk_size` bytes of
uncompressed data compressed independently; when the decompressed chunk size
differs from its stored size, the compression applies, otherwise the chunk is
stored raw. For compressed heaps the last `(chunk_count - 1) * 2` bytes of the
compressed heap hold big-endian `uint16` values `chunk_size - 1` for every chunk
except the last (its size is implied). The uncompressed heap layout is:
`file/xattr data ... | TOC section | package attributes section`, where
`toc_offset = U - attributes_length - toc_length` and
`attributes_offset = U - attributes_length`. Both sections start with their
NUL-separated string table (string bytes + NUL per string + one final NUL) and
then the attribute tree.

Attribute tree encoding: LEB128 tag; `tag == 0` terminates the current child
list/root. For non-zero tags: `x = tag - 1`, `id = x & 0x7F`,
`type = (x >> 7) & 7` (1 int, 2 uint, 3 string, 4 raw),
`has_children = (x >> 10) & 1`, `encoding = (x >> 11) & 3`.
Integer encodings 0..3 are 8/16/32/64-bit big-endian; string encodings 0 inline
(NUL-terminated) / 1 string-table index (LEB128); raw encodings 0 inline
(`size` LEB, then ≤8 bytes) / 1 heap (`size` LEB, `offset` LEB into the
uncompressed heap).

TOC tree: root children are `dir:entry` (id 0) strings; entry attributes:
`file:type` (id 1: 0 file, 1 dir, 2 symlink), `file:permissions` (id 2),
`file:atime/mtime/crtime` (ids 5/6/7 seconds) and `:nanos` (8/9/10),
`file:attribute` (id 11 string name with children `file:attribute:type` id 12
and `data` id 13), `data` (id 13), `symlink:path` (id 14). Package attributes
section uses ids 15+ (`package:name` 15, summary 16, description 17, vendor 18,
packager 19, flags 20, architecture 21, version major 22 / minor 23 / micro 24 /
revision 25, copyright 26, license 27, provides 28, pre-release 36,
install-path 40).
