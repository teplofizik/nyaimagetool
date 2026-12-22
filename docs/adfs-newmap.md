# RISC OS ADFS new-map / FileCore E+ (`fs.adfs-newmap`, read/write)

RISC OS 4/5/6 FileCore "new map" (also called E+ or big map) is the
successor of the old-map ADFS/FileCore format. It supports large discs with
zoned allocation maps, long file names (up to 255 bytes) and big directories
(`SBPr`/`oven`).

- Plugin: `fs.adfs-newmap` (aliases `adfs-newmap`, `adfs-new`, `adfs-eplus`,
  `adfs-e`, `filecore-newmap`, `filecore-eplus`, `riscos4`, `eplus`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/AcornAdfsNewMapFormat.cs`,
  `AcornAdfsNewMapStructures.cs`, `AcornAdfsNewMapReader.cs`,
  `AcornAdfsNewMapWriter.cs`, `AcornAdfsNewMapFilesystemPlugin.cs`.
- Extensions: `adf`, `adl` (detection is content based; the old-map
  `fs.adfs` plugin remains separate).
- Fixture: `NyaFsTests/Fixtures/adfs/adfs-newmap-sample.img.gz`, generated
  independently by `tools/checkers/acorn-adfs/adfs_newmap_tool.py`.
- Tests: `NyaFsTests/AcornAdfsNewMapTests.cs` (independent fixture, writer
  round-trip with long names/large directories/multi-fragment files,
  auto-size and 4096-byte sectors, invalid input, damage handling and
  pipeline load/store).

## Volume layout

All values are little-endian. The boot block is fixed at byte offset
`0xC00` (512 bytes): 112×u32 defect list, 60-byte disc record at boot block
offset `0x1C0`, 3 non-ADFS bytes, and an 8-bit add-with-carry checksum over
the first 511 bytes at offset `0x1FF`. New-map discs have `big_flag & 1` and
`format_version = 1` (big directories).

Disc record (60 bytes):

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | `log2secsize` (512/1024/2048/4096 supported) |
| 1 | 1 | sectors per track |
| 2 | 1 | heads |
| 3 | 1 | density |
| 4 | 1 | `idlen` (fragment id field length, 1..21) |
| 5 | 1 | `log2bpmb` (bytes per map bit, 7..25) |
| 6 | 1 | skew |
| 7 | 1 | boot option |
| 8 | 1 | low sector / flags |
| 9 | 1 | low byte of zone count |
| 10 | 2 | zone spare bits |
| 12 | 4 | root indirect disc address |
| 16 | 4 | disc size low 32 bits |
| 20 | 2 | disc id |
| 22 | 10 | disc name (space padded) |
| 32 | 4 | disc type |
| 36 | 4 | disc size high 32 bits |
| 40 | 1 | `log2share` |
| 41 | 1 | big-map flags (`bit0 = big flag`) |
| 42 | 1 | high byte of zone count |
| 43 | 1 | reserved |
| 44 | 4 | big-directory format version (`1`) |
| 48 | 4 | root directory size (multiple of 2048) |

`secsize = 1 << log2secsize`, `bpmb = 1 << log2bpmb`,
`bpzm = secsize*8 - zone_spare`, `nzones = low | high<<8`.

### Zoned allocation map

The map contains `nzones` sectors and two identical copies placed at

```text
mapZone   = nzones / 2
mapSize   = nzones * secsize
mapAddress= (mapZone * bpzm - 480) * bpmb
```

Each zone sector has a 4-byte header (zone 0 has a 64-byte header including
a copy of the disc record at bytes 4..63):

- byte 0: zone check byte (FileCore accumulate-4-bytes-rotated checksum over
  the zone sector excluding byte 0);
- bytes 1..2: FreeLink, `0x8000 | (firstFreeLocalBit + 24 + (zone==0 ? 480
  : 0))`, or `0x8000` when the zone has no free fragment;
- byte 3: cross-check byte; XOR of all zone cross-check bytes must be `0xFF`
  (the writer sets zone 0 to `0xFF` and others to `0`);
- allocation bits start at byte 64 for zone 0 (after the disc record) and
  byte 4 for other zones, LSB first, and end `zone_spare` bits before the
  sector end.

A fragment is encoded as `idlen` bits of object id (LSB first), zero data
bits, and a `1` stop bit; its allocated disc extent includes the id bits and
stop bit, so the smallest fragment is `idlen+1` map bits
(`(idlen+1)*bpmb` bytes). Free fragments are chained from the FreeLink
header; a free fragment's id bits are the bit offset to the next free
fragment in the zone (0 for the last). Disc address of a map bit is
`(zoneStartBit + localBit) * bpmb`. Zone 0 starts at global bit 0; zone
`z>0` starts at `z*bpzm - 480`; zone 0 has `bpzm - 480` bits, other zones
have `bpzm` bits.

Indirect disc addresses have the form `objectId << 8 | sectorOffset`:
bits 8..28 are the object id, bits 0..7 are a 1-based sector offset within
the object (0 or 1 means offset 0; value `S > 1` skips `(S-1)*secsize`
bytes). Object fragments are concatenated in the order found when scanning
zones from `objectId / idPerZone` cyclically, and within a zone from lower
bit positions.

### Big directories

A directory is a file object whose content starts with:

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | master sequence number |
| 1 | 3 | version (zero) |
| 4 | 4 | `SBPr` |
| 8 | 4 | directory name length |
| 12 | 4 | directory size (multiple of 2048, <=4 MiB) |
| 16 | 4 | entry count |
| 20 | 4 | name heap size (multiple of 4) |
| 24 | 4 | parent indirect disc address |
| 28 | `align4(nameLen+1)` | directory name bytes + CR/padding |

Then `entryCount` 28-byte entries:

```text
u32 loadAddress
u32 execAddress
u32 length (bytes)
u32 indirectDiscAddress
u32 attributes (low byte used)
u32 nameLength
u32 nameOffset (into name heap)
```

The name heap holds each name followed by `0x0D`, padded to a multiple of 4
with zeroes. The last 8 bytes of the directory are `oven`, end sequence
number, 2 reserved bytes, and the directory check byte. The check byte is
the FileCore rotate-13-XOR accumulation of the used header/entries/heap
bytes (whole 32-bit words first, then remaining bytes), then the four bytes
`oven`, then three bytes (end sequence, 0, 0), folded by XORing its four
bytes; this must equal the stored byte. The root directory is named `$`
and has `parent == discRecord.root`; child directories have `parent ==
parentDirectoryIndirectAddress`.

Attributes on disk (internal FileCore format): bit 0 owner R, bit 1 owner
W, bit 2 locked, bit 3 directory, bit 4 public read, bit 5 public write,
bits 6/7 reserved. The reader maps them to POSIX-style modes: owner read
`0400`, owner write `0200` (disabled when locked), public read adds group+
other read (`0044`), public write adds group+other write (`0022`); files
have no execute bit, directories are reported as `0755`. The raw byte is
available as xattr `adfs.access`; `adfs.load` and `adfs.exec` hold the 4-byte
little-endian load/exec addresses as in the old-map plugin. RISC OS names
are stored as Latin-1 bytes up to 255; writer lookup/duplicate detection is
case-insensitive.

## Reader

- Validates boot block checksum, disc record fields, map bounds and the two
  equal map copies, all zone check bytes, the cross-check XOR, fragment
  structure and FreeLink chains.
- Reads root/child big directories via indirect object fragments, checks
  `SBPr`/`oven` version/checksum/name/parent, guards directory cycles and
  depth (64). `IsComplete` becomes false if a file object cannot be read.
- Exposes `Title` (disc name), `DiscId`, `BootOption`, `SectorSize`,
  `TotalSectorsCount`, `MapZones`, `FreeBytes`, `VolumeBytes`.
- Symlinks/devices are not native; all objects appear as files/directories.
  `GetDirectoryIdentity` returns `adfs:<path>` (root `adfs:`).

## Writer

Options (`set ramfs adfs-newmap.<name> <value>`):

- `adfs-newmap.name` — disc name, 1..10 printable ASCII (default `NYAFS`);
- `adfs-newmap.sector` — logical sector size, 512/1024/2048/4096
  (default 512);
- `adfs-newmap.sectors` — volume size in logical sectors (0 = from `FsSize`
  or auto-fit).

`FsSize` (bytes) must be a multiple of the sector size; a conflicting
`sectors` option is rejected. The writer searches for a valid FileCore
layout (`bpmb`, `nzones`, `zone_spare`, `idlen`) matching the volume size and
root big-directory size: starting with `log2bpmb >= log2secsize` and falling
back to smaller allocation units for small 4096-byte-sector volumes. It
checks that the two map copies fit inside the disc, fragments/minimum LFAU
fit each zone, the last-zone overhang (object 1) is valid and the zone 0
boot/object 2 area covers the boot block. Auto mode starts at 10 MiB
(rounded to 1 MiB) and grows until the tree fits.

Allocation uses one fixed object 2 for the map region, the root object in
the map zone (`rootFragId = mapZone * idPerZone`), object 1 for the
last-zone overhang, and one or more contiguous fragments per file/directory
with a unique object id (`zone*idPerZone + slot`). Directory data is written
after all child indirect addresses are assigned; entries are sorted
case-insensitively by name. Files, directories and symlinks (written as
regular files containing the target text, like the old ADFS plugin) are
supported; devices/FIFO/socket are rejected. Names use Latin-1 bytes
1..255, reject controls, DEL, `/`, `.` and `..`, and duplicate names
(case-insensitive) are rejected. `load`/`exec`/`access` xattrs are preserved;
without `adfs.access`, attributes are derived from the POSIX mode.

## Limitations

- Writer emits only new-map **big-directory** discs (`big_flag=1`,
  `format_version=1`); new-map discs with old L/D/E-style directories are
  rejected by the reader.
- No timestamps, owners, groups, ACLs, hardlinks or sharing between files;
  reader supports shared-object sector offsets, writer creates unique
  objects. No sparse files/deleted-file recovery/FAT-style allocation.
- Map validation checks zone/cross checks and free chains, but not the
  FileCore directory/tree consistency passes; damaged non-reachable clusters
  or malformed free chains are reported as errors.
- Writer images must fit in memory (32-bit byte array); one directory is
  limited to 4 MiB; names are Latin-1 up to 255 bytes, not full Unicode.
- The 4096-byte sector small-volume fallback uses `bpmb < sectorSize`
  (e.g., 128-byte map bits for 4 MiB), matching the FileCore layout
  arithmetic and the independent checker/oracle, but no real RISC OS kernel
  mount was available to validate that fallback.

## Validation

- Independent Python tool `tools/checkers/acorn-adfs/adfs_newmap_tool.py`:
  - `gen <out.img.gz>` builds the 12 MiB fixture (`NEWMAPTEST`, disc id
    `0x4321`, 512-byte sectors, 7 zones, bpmb 512, idlen 12): root long
    file, `BIG.BIN` 300000 bytes, empty file, read-only file, `SUB/DEEP`,
    and a 60-entry `Long Directory Name For Many Files` directory.
  - `check <image[.gz]>` validates boot checksum, disc record, map copies,
    zone checks/cross check, fragment chains/free links, big-directory
    headers/checksums/parent/cycles, attributes and SHA-256 of every file.
- Independent oracle: `c-jo/adfs-tools` (Python, separate implementation)
  `Map.validate()`, `BigDir` parser and a walk/extract check validated the
  fixture and C# writer images (12 MiB 512-byte sector, 2,000,000-byte
  multi-fragment file, 4 MiB 4096-byte sector `writer4k.adf`): map valid,
  names/load/exec/attributes and file SHA-256 match.
- Dev tests: `dotnet test NyaFsTests -c Debug --filter
  "FullyQualifiedName~.AcornAdfsNewMapTests."` (6 tests).
