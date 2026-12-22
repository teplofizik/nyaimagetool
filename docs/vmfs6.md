# VMware VMFS6 (`fs.vmfs6`, read-only)

VMFS6 is the clustered datastore filesystem used by VMware ESXi 6.5+.
This plugin reads existing VMFS6 images (format `6.82`, on-disk major
`24`, minor `82`) on a bare partition or a single GPT VMFS partition.
Writing is not implemented: the format has no public formatter or
`mkfs`, so the plugin is deliberately **read-only**.

- Plugin: `fs.vmfs6` (format `vmfs6`, aliases `vmfs6`, `vmware-vmfs6`,
  `vmfs-6`, `esxi-vmfs6`; extension `vmfs6`), **read-only**.
- Code: `Plugins/NyaFsAncientFs/Vmfs6Format.cs`, `Vmfs6Reader.cs`,
  `Vmfs6FilesystemPlugin.cs`.
- Reader is store-backed (`ImageData.ToStore()` / `IRandomAccessStore`),
  so large datastores and sparse/partial fixtures are never fully
  materialized just to open or list them.
- Fixtures (`NyaFsTests/Fixtures/vmfs6/`):
  - `fixture-pb2-v1.parts.gz` + `.ranges` - real ESXi 7.0.3 256 GiB
    datastore from the openvmfs project (`fixture-pb2-v1`), reduced to
    25 captured ranges (38 MiB raw, 184687 bytes gzip). It has
    `.sbc.sf` grown past 131072 sub-blocks, so its block map uses a
    second pointer block stored in `.pb2.sf` (resource 1, cluster 0).
    Includes `pb2`, `pb2/r000`, `pb2/r447` and a 400 MiB indirect file.
  - `synthetic-fixture.parts.gz` + `.ranges` - independently generated
    1 GiB logical volume on a GPT disk (38 MiB fixture compressed to
    39 KiB). It exercises resident data, empty files, file blocks,
    sub-blocks, holes, to-be-zeroed blocks, normal indirect pointer
    blocks, double-indirect pointer blocks, a `.pb2.sf` pointer block,
    large file blocks (512 MiB addressing), multi-block directories,
    symlinks, hardlinks, UTF-8 metadata and hidden system files.
- Generator/checker: `tools/checkers/vmfs6/vmfs6_tool.py`
  (`gen`, `check [--allow-partial] [--list]`).
- Tests: `NyaFsTests/Vmfs6Tests.cs` (7 tests).
- Format reference: openvmfs `docs/format` (erSitzt/openvmfs,
  Apache-2.0), verified against the ESXi fixtures referenced there.

## Layout

All integers are little-endian.

### Partition table and LVM6

A datastore is normally a GPT partition of type GUID
`AA31E02A-400F-11DB-9590-000C2911D1B8` (on-disk bytes
`2A E0 31 AA 0F 40 DB 11 95 90 00 0C 29 11 D1 B8`). The reader also
accepts a bare partition image (or window) that starts directly with the
LVM header behind the partition.

- GPT sectors 512 and 4096 are tried, with both header and entry-table
  CRC32 verified. Exactly one VMFS partition is accepted; multiple
  VMFS partitions require opening the desired partition directly.
- At partition offset `0x100000`: LVM device header magic
  `0xC001D00D`, major version 6 (VMFS5 has 5), alignment `0xCA` =
  4096, flags `0xD2` = 0 (flag 1 is VMFS-L), one volume (`0x66`), one
  extent map (`0xBE` = 0), no chained metadata region (`0xC2` = 0).
- Volume descriptor at `0x100000 + 4096` (512 bytes): logical size
  u64 at `0x00`; state `0x10` must be 1 (normal); name at `0x14`;
  volume UUID 16 bytes at `0x54`; volume id at `0x70`; first/last
  256 MiB unit at `0x78`/`0x80`; device count at `0x90` (must be 1).
- Physical-extent bitmap at partition offset `0x181000` (at least
  4096 bytes), extent table at `0x182000` with 128-byte entries:
  in-use byte @`0x00`, volume id @`0x05`, physical offset @`0x09`,
  logical offset @`0x11`, length @`0x19` (all offsets relative to the
  partition). Entries belonging to the volume are sorted by logical
  offset, must cover the logical size exactly without gaps/overlaps,
  and adjacent physical runs are merged.
- Each logical volume offset is translated through those runs
  (`physical + (offset - logical)`); for small volumes this is simply
  the partition plus `0x1100000` and the logical offset, but the
  general mapping also handles larger volumes and non-zero physical
  offsets.

### Filesystem descriptor

At volume offset `0x200000` (inside `.vh.sf`):

| Offset | Size | Field |
| --- | --- | --- |
| 0x00 | 4 | magic `0x2FABF15E` (`0x2FABF15F` = VMFS-L, rejected) |
| 0x04 | 4 | major version `24` |
| 0x08 | 1 | minor version `82` (shown as `6.82`) |
| 0x09 | 16 | datastore UUID |
| 0x19 | 4 | configuration flags; bit `0x4` is required |
| 0x1D | 128 | label (NUL-terminated UTF-8) |
| 0x9D | 4 | disk block size `512` |
| 0xA1 | 8 | file block size `1 MiB` |
| 0xA9 | 4 | creation time (Unix seconds) |
| 0xAD | 4 | snapshot id |
| 0xB1 | 16 | LVM volume UUID (must match the volume descriptor) |
| 0xD1 | 4 | first `.fdc.sf` cluster group offset `0x10000` |
| 0xD5 | 4 | clusters per group in `.fdc.sf` (`8`) |
| 0xD9 | 4 | sub-block size `64 KiB` |
| 0xDD | 4 | journal slots per transaction (`64`) |
| 0xE1, 0xE9 | 8+4 | descriptor offset/address of `.pb2.sf` |
| 0x105, 0x10D | 8+4 | descriptor offset/address of `.sdd.sf` |
| 0x130 | 4 | physical sector size `512` |
| 0x134 | 4 | metadata alignment `4096` |
| 0x138 | 2 | small-to-large file block shift `9` (large block 512 MiB) |
| 0x13E | 2 | pointer block shift `16` (64 KiB pointer blocks) |
| 0x140 | 2 | small file block address bits `44` |
| 0x144 | 4 | to-be-zeroed granularity `1 MiB` |

The geometry fields are validated against the verified VMFS 6.82
layout. System file descriptors sit at volume offset `0x720000`
(`round_down_MiB(4096 * 1024 + 0x3FFFFF) + 0x10000 + 8 * 8192` for
`0xD1`/`0xD5` above). Fixed descriptor numbers: 0 root, 1 `.fbb.sf`,
2 `.fdc.sf`, 3 `.pbc.sf`, 4 `.sbc.sf`, 5 `.vh.sf`, 6 `.pb2.sf`,
7 `.sdd.sf`; each system descriptor address is `(n << 22) | 4`.

### Addresses, resources and block maps

64-bit block addresses use the low 3 bits as a type:

| Type | Name | Layout |
| --- | --- | --- |
| 0 | null | whole value 0: hole |
| 1 | SFB, small file block | TBZ bits 7..14, cluster bits 15..45, resource bits 51..63 |
| 2 | SB, sub-block | cluster bits 6..41, resource bits 56..63 |
| 3 | PB, pointer block | cluster bits 6..41, resource bits 56..63 |
| 5 | PB2, second pointer block | cluster bits 6..41, resource bits 56..63 |
| 7 | LFB, large file block | TBZ bits 7..14, block bits 15..45 |

Bit 5 is copy-on-write and is refused. TBZ bitmap value 1 means
"to be zeroed" (reads as zeros); other values are refused. Unknown
bits are refused. A `null`, `0` pointer, or missing pointer block is a
hole, not end-of-file. PB addresses use `.sbc.sf`; PB2 addresses are
allowed only in cluster 0 of `.pb2.sf`. PB addresses in `.pbc.sf` are
refused (`.pbc.sf` is empty on VMFS6).

Resource files `.fdc.sf` (8192-byte descriptors), `.sbc.sf` and
`.pb2.sf` (64 KiB resources) start with a `0x58`-byte resource header:
resources per cluster @`0x00`, clusters per group @`0x04`, first group
offset @`0x08`, resource size @`0x0C`, group size @`0x10`, cluster
group count @`0x18`, signature `rfmd` (`0x72666D64`) @`0x20`, flags
@`0x28` (bit 1 = nested resources, refused), child-header offset @`0x34`.
Resource `<c, r>` lies at file offset
`first_group + group * group_size + clusters_per_group * 8192 +
in_group * resources_per_cluster * resource_size + r * resource_size`.
The system resource files are opened in dependency rounds because a
block map can need another resource (`.sbc.sf` needs `.pb2.sf` on the
real fixture). `.fbb.sf` is checked for its large header and nested
small-block header at `0x1000` (512 SFB per cluster).

File descriptors are 8192 bytes: a 4096-byte lock block (lock type
`0x10C00001` @0, own volume offset @4, lock mode @0x24), then metadata
at `0x1000`: own address @0, link count @8, type @`0x0C` (2 directory,
3 file, 4 symlink, 5 system, 6 raw device map), length @`0x14`, block
size @`0x1C`, block count @`0x24`, mtime/ctime/atime @`0x2C`, uid/gid
@`0x38`/`0x3C`, mode @`0x40`, addressing mode @`0x44`, to-be-zeroed
count @`0x48`/`0x54`, copy-on-write count @`0x4C`/`0x58`, signature
`fdmd` (`0x66646D64`) @`0x64`, block offset shift @`0x89`; resident
data is at `0x1200` (up to 3584 bytes), the 320-entry address array at
`0x1600`.

Addressing modes:

| Mode | Meaning |
| --- | --- |
| 0 | no addresses (empty file / raw device map) |
| 1 | direct address array (SFB/LFB) |
| 2 | direct address array of 64 KiB sub-blocks |
| 3 | one-level pointer blocks (each 8192 entries) |
| 5 | one-level pointer blocks stored in `.pb2.sf` |
| 0x10D0 | two-level pointer blocks |
| 0x10D1 | resident data in the descriptor |

Block maps are built by walking address arrays and pointer blocks;
neighbouring data/to-be-zeroed blocks adjacent on the volume are
merged, holes are merged, and the map is clipped to the file length.
SFB/LFB addresses use the file offset modulo their block size
(1 MiB / 512 MiB), so one large block can back many 1 MiB entries.

### Directories and files

A directory is itself a file: a `0x10000`-byte header block followed by
4096-byte blocks at `0x10000 + n * 4096`. The header starts with
version `0x00F50001` @0, entry count (including `.` and `..`) @4,
allocated block count @8, allocation map block count @`0x0C`, map
block numbers @`0x10`, entry slots for `.` at `0x3B8` and `..` at
`0x4D8` (288 bytes each). Directory blocks have a 64-byte header:
version u16 @0, type u16 @2 (1 entries, 2 links, 3 allocation map),
total slots u16 @4, free slots u16 @6, 56-byte slot bitmap @8 (bit 0
= in use); entry slots are 288 bytes starting at `0x40` (type u32 @0,
descriptor address u32 @4, generation @8, hash @`0x0C`, offset
@`0x10`, NUL-padded UTF-8 name @`0x18` up to 256 bytes). Allocation
map blocks describe 8064 directory blocks each, high nibble first;
block type 1 is an entry block, type 3 the map itself. System entries
(kind 5) are hidden from listings.

Symbolic links are files of type 4 whose content is the UTF-8 target
path (resident or block-backed); they are not followed by the reader.
Hardlinks are multiple directory entries sharing one descriptor
address: the reader exposes the descriptor address as `InodeId` and
`LinkCount` from metadata. Regular file types 3 and 6 are exposed;
raw device map content (type 6) is not interpreted. `ReadDevice`
returns null (VMFS6 has no separate device/FIFO/socket node types).

Heartbeats occupy 1024 slots of 4096 bytes at volume offset
`0x300000`; the reader counts slots whose state is neither 0 nor
`0xABCDEF01` (free) and exposes the count as `ActiveHeartbeats`.
An open-for-write file descriptor has lock mode 1 or 3; the reader
still exposes the tree but marks `IsComplete=false` (the journal is
not replayed, so the last blocks of such a file may be missing).

## Reader API

`Vmfs6Reader(byte[]/ImageData)`:

- properties: `Label`, `Version` (`"6.82"`), `Uuid`, `Capacity` (logical
  volume size), `FileBlockSizeBytes`, `ActiveHeartbeats`,
  `PartitionOffset`, `VolumeBytes`, `IsComplete`;
- `TryGetRootFsItem(out uid, out gid, out mode)` returns root
  uid/gid/permission bits;
- `GetDirectoryIdentity(path)` returns `vmfs6:<descriptor address>`
  for directories (root is `vmfs6:4`) or null;
- `ReadDir(path)`, `Read(path)`, `ReadLink(path)`, `ReadDevice(path)`.

Opening validates the GPT/partition, LVM header/alignment/extents,
geometry, volume UUID match, resource headers and `rfmd` signatures,
`.fbb.sf` headers, root descriptor position/type, and rejects VMFS-L,
unsupported versions, multi-device or chained LVM layouts, nested
resources, copy-on-write blocks, and `.pbc.sf` pointer blocks.
Corrupt directory/entry/file metadata sets `IsComplete=false` and
yields empty/bounded results; fatal header/root errors throw
`InvalidOperationException`. Path components `..` are rejected.

## Limitations

- Read-only; no VMFS6 writer (no public/vendor formatter or writer
  specification; rebuilding a valid clustered volume is out of scope).
- Single-image, single-volume, single-device LVM6 only. Multi-device
  extended datastores (`headers` on several devices) and VMFS-L/VMFS5
  are refused.
- Only format 24.82 and the verified 4096-byte alignment/512-byte
  sector/1 MiB file block/64 KiB sub-block geometry are accepted.
- No journal replay (`HT6J` transactions), no snapshot/resignature
  state handling, no copy-on-write/reflink blocks, no `.pbc.sf`
  pointer blocks, no nested resource groups.
- Directories list linearly; the in-directory hash table is not used.
- `ReadDevice` is not supported and raw device map descriptors are not
  exposed as content.
- GPT images with more than one VMFS partition are rejected; open the
  partition image/window directly instead.

## Validation

- `tools/checkers/vmfs6/vmfs6_tool.py gen <prefix>` rebuilds the
  committed `synthetic-fixture` **byte-for-byte** (ranges and
  deterministic gzip parts).
- `vmfs6_tool.py check NyaFsTests/Fixtures/vmfs6/synthetic-fixture`
  parses the packed partial image independently and walks the whole
  tree: 4 directories, 33 file names (32 unique file inodes),
  1 symlink, 1 hardlinked inode, expected hashes/lengths, and
  `RESULT: OK`.
- `vmfs6_tool.py check .../fixture-pb2-v1 --allow-partial` validates
  the real openvmfs partial image headers/resources and root directory
  listing; root contains seven directories (`pat`, `files`, `dbl`,
  `pb2`, `ovmfs-frag7`, `frag`, `aged`).
- C# tests (`Vmfs6Tests.cs`, 7 tests) cover both fixtures, GPT vs bare
  partition detection, pipeline inspection, all block map modes,
  metadata/symlinks/hardlinks, universal import (`ReadToFs`) on the
  synthetic tree, unsupported version/geometry/LVM/VMFS-L/PB2/COW
  rejection, locked-file incompleteness, damaged directory maps/blocks,
  `..` rejection, and empty/missing entries.
- The real `fixture-pb2-v1` test reads the eight openvmfs reference
  files (`pb2/r{000,030,445,447}/...`) and checks their exact
  SHA-256-derived 8192-byte contents, directory counts 449/600/508 and
  the 400 MiB `pb2/r447/big` metadata. Full 400 MiB content is not
  materialized because only metadata/small ranges are captured in the
  partial fixture.
- No ESXi/vmfs-tools kernel or FUSE mount oracle was available in the
  test environment; validation relies on real openvmfs fixtures and
  their recorded ESXi truth hashes, the independent Python checker, and
  the synthetic fixture.
