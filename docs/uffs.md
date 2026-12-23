# RT-Thread UFFS (`fs.uffs`)

UFFS (Ultra-low-cost Flash File System) is the small NAND flash filesystem
from RT-Thread-packages/uffs (<https://github.com/RT-Thread-packages/uffs>,
LGPL-2.1). It has no superblock: identity and geometry are recovered by
scanning per-page spare tags. The plugin `fs.uffs` implements reading and
writing raw NAND dumps (each physical page is `page_data_size` bytes followed
by `spare_size` bytes).

- Plugin: `fs.uffs` (format `uffs`, aliases `uffs`, `rtthread-uffs`,
  `rtt-uffs`, `rt-thread-uffs`, `ultra-fast-flash`; extension `.uffs`),
  **read/write**.
- Code: `Plugins/NyaFsMcuFs/Uffs{Image,Reader,Builder,FilesystemPlugin}.cs`.
- Reference: RT-Thread-packages/uffs `src/uffs/{uffs_flash.c,uffs_tree.c,
  uffs_buf.c,uffs_public.c,uffs_fs.c,uffs_ecc.c,uffs_crc.c}` and the file
  emulator `src/emu/uffs_fileem*.c` (`uffs_oracle.c` harness was used on a
  WSL build for fixture/oracle validation).
- Fixture: `NyaFsTests/Fixtures/uffs/uffs-sample.bin.gz` (6454 B gzip,
  811008 B raw).
- Checker/generator: `tools/checkers/uffs/uffs_tool.py` (`check`, `extract`,
  `gen`).
- Tests: `NyaFsTests/UffsTests.cs` (4 tests).

## Geometry and options

There is no stored geometry. Raw file size must be
`blocks * pages_per_block * (page_size + spare_size)`; auto-detection tries
standard page sizes (512 first, then 2048/1024/4096/256), physical spare
sizes (auto 16/32/64/128 plus common multiples of 4), pages-per-block
(32/64/16/8/4/2) and spare status offsets. Structural validation requires
used blocks to start with a valid sealed page-0 tag, all good tags in a block
to share type/parent/serial, valid page ids/data lengths and valid 152-byte
FileInfo names. Because erase-block size is not encoded, a small image whose
blocks use fewer pages than a candidate pages-per-block is inherently
ambiguous; the first matching standard geometry wins (32 pages/block first).

Options (preserved on load and reusable on `store`):

| Option | Default | Meaning |
| --- | --- | --- |
| `uffs.page-size` | `512` | NAND page data size: 256/512/1024/2048/4096 |
| `uffs.spare-size` | `0` | Physical OOB size per page (multiple of 4); `0` auto maps 512->16, 1024->32, 2048->64, 4096->128 |
| `uffs.pages-per-block` | `32` | 2..64 (tag `page_id` is 6 bits) |
| `uffs.blocks` | `0` | 0 = derive from `FsSize`, or default 64/grow for new volume |
| `uffs.status-offset` | `5` | Bad-block marker byte offset in spare (0..8) |

The spare must fit the native UFFS layout:
`spare_data_size = max(9, 9 + ecc_size, status + 1) + 1`, where
`ecc_size = 3 * ceil(page_size / 256)` (soft ECC). Maximum physical spare is
128 bytes.

## Page, mini header, ECC and spare

Page data (`page_data_size` bytes, all FF when erased):

- `[0]` mini-header `status`: `0` for a written page, `FF` for erased.
- `[1]` reserved (`FF`).
- `[2..3]` CRC16 (LE) over bytes `[4..page_data_size)`; UFFS CRC16 uses
  reflected polynomial `0x8408`, init `0xFFFF`, no final XOR (same as
  `uffs_crc16sum`).
- `[4..]` payload padded with `FF`; capacity `page_data_size - 4`.
- Soft ECC: 3 bytes per 256-byte chunk over the whole page including the
  mini header and `FF` padding. The ECC parity matrix is generated from the
  eight column basis vectors `55 59 65 69 95 99 A5 A9` with line parity and
  line-parity-prime tables. The checker validates both data ECC and tag ECC.

8-byte little-endian tag (`uffs_TagStoreSt`):

| Bits | Field | Notes |
| --- | --- | --- |
| word0 bit0 | dirty | 0 for written pages |
| bit1 | valid | 0 valid, 1 invalid |
| bits2-3 | type | 0 DIR, 1 FILE, 2 DATA, 3 reserved |
| bits4-5 | block_ts | 2-bit timestamp, values advance `(prev+1)%3` |
| bits6-17 | data_len | payload bytes in this page (1..capacity) |
| bits18-31 | serial | object serial (DIR/FILE) or DATA block index `fdn` |
| word1 bits0-9 | parent | parent directory serial, or file serial for DATA |
| bits10-15 | page_id | logical page index (0..pages_per_block-1) |
| bits16-19 | reserved | written as `F` |
| bits20-31 | tag_ecc | 12-bit ECC8 over the 8 tag bytes with `tag_ecc=FFF` |

Native spare layout (`status_offset = s`, `s <= 8`):

- `s < 8`: `spare[0..s-1] = tag[0..s-1]`, `spare[s] = status/bad-block`
  (`FF` good), `spare[s+1..8] = tag[s..7]`.
- `s == 8`: `spare[0..7] = tag[0..7]`, `spare[8] = status`.
- `spare[9..9+ecc_size-1] = data ECC`.
- `spare[spare_data_size-1] = seal` (`0` sealed, `FF` erased). For soft ECC
  this is index `9 + ecc_size`; bytes beyond `spare_data_size` stay `FF`.
- Default `s=5`, page 512, spare 16: `10 26 08 00 01 ff 00 cf 03 3f fc c3 ff ff ff 00`
  (tag bytes split around the `FF` status byte at spare[5]).

A bad block is marked by a non-`FF` status byte on page 0 (UFFS emulator
injects bad block 5 by default). Bad blocks are skipped.

## Object model and reconstruction

- Root directory is implicit serial `0` (`ROOT_DIR_SERIAL`); it has no block.
  Children point to it with tag `parent = 0`.
- Every non-root DIR or FILE owns a block:
  - page 0 holds a 152-byte `uffs_FileInfoSt`:
    `attr u32` (`0x80` directory, `0x01` writable), `create_time u32`,
    `last_modify u32`, `access u32`, `reserved u32`, `name_len u32`
    (1..128), `name[128]` zero-padded UTF-8.
  - DIR blocks have only page 0; directory membership is defined by the
    `parent` tag of child DIR/FILE blocks.
  - FILE blocks also store file bytes on pages `page_id = 1..ppb-1` (up to
    `(ppb-1) * (page_size-4)` bytes).
- Continuation DATA blocks have `type=DATA`, `parent=file serial`,
  `serial=fdn` (1-based sequential) and pages `page_id=0..ppb-1` (up to
  `ppb * (page_size-4)` bytes). File content = head block pages 1.. +
  DATA blocks sorted by `fdn`; UFFS stores no explicit file size, length is
  the sum of page `data_len` values.
- Logical page selection inside a block: highest physical page with a good
  tag for that `page_id` (old copies from append/recovery remain earlier).
- Duplicate block identity (`(type,serial)` for DIR/FILE,
  `(parent,serial)` for DATA): UFFS keeps the block with the **older**
  2-bit timestamp, because a newer copy may be an interrupted block-recovery
  copy; on equal timestamps the later-scanned block wins.
- Modes: uid/gid 0; UFFS has only dir/write attr. Reader maps writable to
  0755/0644 and read-only to 0555/0444; root is 0755. Writer sets
  `FILE_ATTR_WRITE` when any write permission bit is present.
- Timestamps: `create_time`/`last_modify` are Unix seconds; 0 maps to
  `DateTime.MinValue` in the universal model. Writer writes supplied
  `Created`/`Modified` (0 when unset).
- No symlinks, device nodes, FIFOs, sockets or hardlink identity.

## Detection limits and writer

- Auto-detection cannot recognize an **all-FF empty formatted volume**,
  because UFFS stores no metadata at all when empty. `fs.uffs` detection
  requires at least one used block; explicit loading/geometry still parses an
  all-FF volume as an empty root. Detection also cannot distinguish a
  nonstandard pages-per-block that leaves unused trailing block pages all
  equal to FF in *every* block (inherent ambiguity); use `store` with matched
  geometry if needed.
- `Writer` builds a clean fresh image: all erased blocks `FF`, one object
  block per node (serial pre-order 1..1022 max; `MAX_UFFS_FSN=0x3ff`), DATA
  blocks from block `nodes.Count`, timestamp `block_ts=1`, page 0 FileInfo
  and continuation pages with valid mini header/CRC16, soft ECC, tag ECC and
  seal. Names are UTF-8 up to 127 bytes (UFFS clamps to 127 to reserve a
  terminator; reader accepts 128).
- Size/blocks: `FsSize > 0` fixes block count (must match `uffs.blocks` if
  set); `FsSize == 0` uses `uffs.blocks` or default 64 blocks and grows to
  `needed + 4` free blocks when content needs more. Fixed volumes that do
  not fit are rejected. Image cap 128 MiB, max 65535 blocks.
- `CheckFilesystem` validates geometry options, names, file/dir-only tree
  and object count; unsupported types are rejected by builder methods.
- Writer timestamps/attrs are validated by the original UFFS C reader; the
  original oracle has no metadata check beyond names/sizes/content, so
  attributes/times are additionally covered by C# round-trip tests.

## Fixture and validation

`NyaFsTests/Fixtures/uffs/uffs-sample.bin.gz` is an 811008-byte raw NAND dump
(512 data + 16 spare, 32 pages/block, 48 blocks, status offset 5, soft ECC)
generated by the original UFFS C library + file emulator (`uffs_oracle gen`):
- 27 used blocks, bad block 5, erased blocks FF;
- 24 entries (4 directories, 20 files):
  `binary.bin` 2000 B pattern, `empty.txt` empty, `hello.txt` "Hello UFFS
  v2!\n" (rewritten, old copy garbage-collected), `repeat.txt` 5400 B,
  `zeros.bin` 2000 B zeros, `trail.bin` 8 B, `large.bin` 50000 B spanning
  head + 3 DATA blocks, 126-byte name (`122 n + .txt`), UTF-8
  `привет.txt`, `dir1/nested.txt`, `dir1/deep/leaf.bin`, `empty_dir`,
  `many/f000..f007.txt`; deleted `gone.txt` and renamed `rename_me.txt` ->
  `renamed.txt`.
- Original oracle expected FNV-1a hashes/sizes are reproduced by the plugin
  reader and by the C# writer round-trip (all 24 entries; the earlier bad
  block 5 disappears in the fresh writer output).
- Original UFFS `uffs_oracle_noinj check` (emulator injection disabled, so
  valid block 5 is not overwritten) reads C# writer outputs:
  - fixture round-trip: 48 blocks/512/16, 24 entries, all FNV hashes match;
  - fresh 512/16/32/64-block tree: 10 entries (60000-byte pattern multi-block
    file, read-only `0444`, empty, long/UTF-8 names, dirs), hashes/sizes
    match;
  - fresh 2048/64/32/64-block tree: 4 entries (100000-byte file across DATA
    blocks, empty read-only file, nested file), hashes/sizes match.
- Original oracle also reads the Python checker/generator output (16-block
  512/16/32 sample, 8 entries) and C# reader parses it too.
- Independent Python `uffs_tool.py check` validates geometry/tag structure,
  page CRC16, tag ECC8, data ECC, block/duplicate rules, directory tree and
  extracted SHA-256 on fixture, writer outputs and generated images;
  `uffs_tool.py gen` builds a valid independent 512/16/32 16-block sample
  (allowed by original UFFS oracle and parsed by C# plugin).

Known limitations: native UFFS UFFS_LAYOUT_FLASH/custom vendor layouts are
not supported; hardware/auto ECC (no stored data ECC) is not parsed as a
separate option; ECC errors are not corrected (reader ignores ECC and checks
tags/CRC only; Python checker validates ECC strictly unless `--no-ecc-check`);
partial-page write / unclean-page recovery markers are treated as invalid
tags; mount never modifies the source image.
