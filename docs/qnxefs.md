# QNX EFS / F3S (`fs.qnxefs`, read/write)

QNX EFS ("Flash 3" / F3S) is the extent-based raw-NOR flash filesystem used
by QNX 4/Neutrino embedded devices. Data is stored in erase units with a
growing-downward header array at the end of each unit, copy-on-write
"supersede" pointers, and a logical-unit map stored in every unit.

- Plugin: `fs.qnxefs` (aliases `qnx-efs`, `qnxefs`, `f3s`,
  `qnx-flash-efs`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/QnxEfsReader.cs`, `QnxEfsWriter.cs`,
  `QnxEfsFilesystemPlugin.cs`.
- Extension: `efs`. Detection scans for `QSSL_F3S` boot records and
  validates the unit-info record, boot header pointer and geometry, so
  decoy signatures in raw flash dumps are ignored.

## Layout

A partition starts on a `unit_size` boundary (unit size = `1 << unit_pow2`,
e.g. 4 KiB or 128 KiB). Each unit has:

- text area from offset 0 upward, aligned to `1 << align_pow2` (usually 4);
- 32-byte extent headers from `unit_size - 32` downward (index 0 at the
  very end). Index 0 is the unit-info text extent, index 1 the logical
  unit map; the array ends at the header with `EXT_LAST` (0x80) set.
- A spare unit has only one header (`EXT_LAST`) and is excluded from the
  logical map.

Extent header (32 bytes, partition byte order - determined from the boot
record / unit_info byte `'L'` or `'B'`):

| offset | size | field |
|---|---|---|
| 0 | 4 | status0 |
| 4 | 4 | status1 |
| 8 | 4 | status2 |
| 12 | 6 | ECC/spare bytes |
| 18 | 1 | reserve (`0xFF`) |
| 19 | 1 | text offset high |
| 20 | 2 | text offset low (pre-shift) |
| 22 | 2 | text size |
| 24 | 2+2 | next extent pointer: logical unit, header index |
| 28 | 2+2 | supersede pointer: logical unit, header index |

`status0` bits: `0x02` NO_NEXT, `0x04` NO_SUPER, `0x08` NO_SPLIT, `0x80`
EXT_LAST, `0x400` BASIC, condition mask `0x70` (`0x30` allocated, `0x10`
deleted, `0x70` free, `0x00` bad), type mask `0x300` (`0x100` system,
`0x200` directory entry, `0x300` file data). Text offset is
`(((hi << 16) | lo) << align_pow2)`.

Special extent texts:

- `unit_info` (16 B): struct_size `0x10`, endian char `'L'`/`'B'` @2,
  pad `0xFF` @3, unit_pow2 @4, reserve `0xFFFF` @6, erase count @8,
  boot extent pointer @12 (logical unit 1, index 2).
- `unit_logi` (24 B): struct_size `0x18` @0, logical unit number @2,
  age @4, MD5/info 16 B @8.
- `boot_info` (24 B): struct_size `0x18`, rev `3.0` @2/3, signature
  `QSSL_F3S` @4, physical `unit_index` @12, `unit_total` @14,
  `unit_spare` @16, `align_pow2` @18, root pointer @20/22.
- `dir_entry`: struct_size 8 @0, moves @2, `namelen` including NUL @3,
  first extent pointer @4/6, name bytes + NUL padded to 4 bytes @8,
  `stat` at `8 + ((namelen + 3) & ~3)`: struct_size `0x14`, mode u16,
  uid/gid u32, mtime u32, ctime u32.
- Directory children are a chain of directory-entry extents linked by the
  header `next` pointer from the parent entry's `first` pointer; files and
  symlinks are chains of file-data extents. A zero-length file/directory
  has a zero-text extent. Symlink targets are ordinary data bytes.
- Copy-on-write: if `NO_SUPER` is clear, the supersede pointer leads to the
  newer extent; the reader follows supersede chains and only follows
  allocated current extents.

## Reader

- Scans a raw image for all valid EFS partitions (`QSSL_F3S` boot records,
  unit_info endian/unit_pow2 validation, boot header text offset match,
  partition bounds, overlap filtering). Little- and big-endian images are
  supported.
- Builds logical-to-physical unit maps from `unit_logi` extents, resolves
  extent pointers through supersede chains, reads directory and data
  chains, and exposes modes: regular files, directories, symlinks, FIFO,
  character/block devices, sockets (content for files/symlinks).
- One partition is mounted as `/`. If an image contains several partitions
  they are exposed as `/partition1`, `/partition2`, ... (each with the
  partition's root metadata).
- Hidden raw history: by default deleted/superseded extents are not exposed
  in the live tree.
- Optional deleted-file recovery: `new QnxEfsReader(Data, SourceName,
  RecoverDeleted: true)` (or `new QnxEfsReader(Data, null, true)`) scans all
  extents of every generation and attaches a synthetic `/lost+found`
  directory under each partition root that has recovered items. The live
  tree is otherwise unchanged; without the flag no `/lost+found` is created.
  Reader properties: `RecoverDeleted`, `RecoveryIncomplete` (true when a
  candidate chain is broken/unrecoverable) and `RecoveredFileCount`.
  Layout:
  - `/lost+found/deleted/<parent-path>/<name>` — deleted directory entries
    whose data chain resolves (newest supersede version and newest dirent by
    `NO_SUPER`, mtime, physical unit/extent);
  - `/lost+found/unrecoverable/<parent-path>/<name>` — named deleted files
    whose chain hits a free/live/wrong-type/reused extent (0 bytes,
    `RecoveryIncomplete = true`);
  - `/lost+found/old/<parent-path>/<name>` — leftover deleted or superseded
    extent runs attributed to the file (live or deleted) whose directory
    entry still reaches them;
  - `/lost+found/unnamed/unit<phys>_extent<index>` — runs of deleted or
    superseded file extents no directory entry reaches.
  Parent paths come from live directory chains including deleted/superseded
  directory entry links; `/` and NUL in recovered names become `_`, and name
  collisions get `~2`, `~3`, ... suffixes. Only regular files are recovered;
  deleted directories/symlinks/devices are not.
- No inode numbers exist in EFS; `InodeId` is not reported. Root
  uid/gid/mode come from the root directory entry.
- `VolumeBytes` is the single partition size, or the whole image size for
  multi-partition images; `IsComplete` becomes false on malformed/truncated
  chains or invalid entries.

## Writer

Options (`set ramfs efs.<name> <value>`):

- `efs.unit-bytes` — erase unit size in bytes, power of two 512..16777216
  (default 4096);
- `efs.units` — total unit count when `FsSize` is not set (default 16);
- `efs.spare` — number of spare units, `< units` (default 1);
- `efs.align` — text alignment power of two (default 2 = 4 bytes);
- `efs.endian` — `little` (default) or `big`.

If `FsSize` is set it must be a multiple of the unit size and takes
precedence over `efs.units`. The writer emits a single bare EFS partition
(no leading/gap/multi-partition raw flash wrapper) of exactly
`units * unit_bytes` bytes:

- all logical units 1..(`units - spare`) are formatted with unit_info and
  unit_logi records; the spare units get the one-header spare layout;
- logical unit 1 carries boot_info at index 2 and the root directory entry
  at index 3; root pointer is `(1, 3)`;
- extents are packed greedily into units with 4-byte alignment and
  32-byte headers at the end; files are split into chunks (up to
  `min(4096, unit_size/4)` bytes) with next-extent chains;
- names are UTF-8 up to 254 bytes (no `/`, NUL or `.`/`..`, duplicates
  rejected); directories are sorted; symlinks store target bytes; FIFO /
  socket / character / block nodes are written with their full mode type;
- all extents are allocated (`cond=0x30`), NO_SUPER/NO_SPLIT/BASIC set,
  NO_NEXT on last chain extent, EXT_LAST on the last header of each unit;
  ECC bytes are `0xFF`; pointers are little/big endian per `efs.endian`.

Limitations: no transaction/supersede history generation by the writer, no
multi-partition raw wrapper preservation, no native `mkefs` oracle; device
major/minor are not stored by EFS (reader returns 0:0). Recovery is read-only
and only handles regular files (directories, symlinks and device nodes are not
recovered); it does not modify the image.

## Verification

- Real QNX EFS fixture `NyaFsTests/Fixtures/qnxefs/efs-qnx.img.gz`
  (2 MiB raw dump, 128 KiB units, 4 units / 1 spare, 512 KiB partition):
  compared entry-for-entry (names, types, modes, uid/gid, mtime, content,
  symlinks, FIFO) against the reference tar `efs-qnx.tar.gz` generated on
  QNX; all 30 tar entries match.
- Synthetic fixtures from `qnxprobe` `tools/make_efs_fixtures.py`:
  `efs-le.img.gz` and `efs-be.img.gz` (two partitions, decoy signatures,
  deleted/superseded history, non-zero boot `unit_index`, logical order
  2/3/1/spare/4/5). Reader finds both partitions in both byte orders,
  ignores decoys/deleted/old versions and matches all live hashes, modes,
  timestamps and symlink targets.
- `NyaFsTests/QnxFlashFsTests.cs` (15 tests total for EFS+ETFS): EFS reader
  against real tar, plugin import, synthetic LE/BE multi-partition,
  writer round-trips at unit sizes 4096 (LE/BE) and 512 (LE) with nested
  directories, long names, empty files/dirs, FIFO, symlink, 6 KB multi-
  extent file, and invalid input rejection.
- `NyaFsTests/QnxRecoveryTests.cs`: EFS recovery on the synthetic LE/BE
  fixtures recovers the same six candidates as `qnxprobe`'s
  `recover_deleted()` / `efs.known.json` (old.log, gone.bin, unrecoverable
  broken.dat, old gone.bin extent, old current.log extent, unnamed run) with
  matching SHA-256 in both byte orders; real `efs-qnx.img.gz` recovers
  `deleted/this_file_is_removed` (16 bytes, equal to the live
  `this_file_is_a_copy`) and `old/this_file_is_large` (10240-byte superseded
  range), while default readers have no `/lost+found`.
- Independent `qnxmount` EFS parser (Kaitai spec generated from QNX
  `f3s_spec.h`, run in WSL) reads our 4096-byte LE writer image: all 11
  visible entries, nested paths, long name, modes, symlink target and file
  contents match. Big-endian output is checked by our reader and by the
  BE fixture; qnxmount's own parser is little-endian only.
- CLI `load ... ls / ... store ... ramfs qnxefs` round-trip works.
- `qnxfs.narod.ru/qnxfs-03-may-2009.tgz` is the QNX4 Linux driver/kernel
  source archive, not an EFS/ETFS image; unrelated to this format.

References: `NetherlandsForensicInstitute/qnxmount` EFS spec/interface,
`abrignoni/qnxprobe` EFS walker and `make_efs_fixtures.py`, QNX
`fs/f3s_spec.h` (RunZeJustin/qnx660).
