# Disk images and partition tables

`image.disk` (alias `disk`, built into NyaFs) reads a raw disk image, exposes
its partitions to the regular pipeline, and writes the disk back while
preserving the original table layout.

## Supported partition tables

| Type (`TableType`) | Table | Notes |
| --- | --- | --- |
| `mbr` | MS-DOS MBR (primary + EBR chain) | `55 AA`, CHS fallback |
| `gpt` | GUID Partition Table | protective MBR, primary/backup headers |
| `mac` | Apple Partition Map | DDM `ER` + `PM` entries; DDM block size (512/1024/2048/...) |
| `bsd` | BSD disklabel | label at offset 64, 0, 512, 576, 1024 or 1536; skips unused/whole-disk entries |
| `sun` | Sun VTOC / disklabel | sector 0, magic `0xDABE`, XOR checksum, CHS cylinders |
| `dvh` | SGI Disk Volume Header | block 0, magic `0x0BE5A941`; skips volume-header (type 0) and whole-volume (type 6) entries |
| `amiga` | Amiga Rigid Disk Block | `RDSK` in the first 16 blocks, `PART` chain, checksums, CHS cylinders |
| `atari` | Atari ST AHDI / ICD / XGM | no magic; 512-byte root sector with `hd_size` and bounds checks; ICD entries and chained XGM logical partitions |
| `pc98` | NEC PC-98 | `AA55` magic + IPL signature (`IPL1`, `Linux 98`, `GRUB/98 `), 16 CHS entries, cylinder-aligned partitions |
| `aix` | AIX LVM | `_LVM` record at sector 7, VGDA/LVD/LVN/PVD, exposes contiguous logical volumes |

Detection order is GPT/MBR first (when the MBR signature is present), then the
other labels by their magic/structural checks. A nested BSD disklabel inside an
MBR slice is detected when the slice is inspected as a child image. Partitions are returned as
`Unknown` children with their `Offset`/`Size` and the table's block size; the
normal pipeline detects the filesystem/kernel inside each one.

Useful for `inspect`/`load`:

```text
load disk.img
ls /
extract MacHD out/
```

## Writing

`store out.img all disk` preserves the source image byte-for-byte when nothing
is dirty. A dirty partition is rebuilt and copied into its original slot; a
dropped partition keeps its table entry and has its data area blanked. The
original partition table is not regenerated, so for an existing image the
layout is preserved.

Fresh disks from a declarative layout (`mkimage disk`, `build`) support all
tables listed above (`table:` accepts the names from the first column; aliases
`msdos`, `apm`, `sgi`/`sgi-dvh`, `rdb`, `pc-98`, `aix-lvm` are also accepted).

`inspect` shows the disk layout as a multi-line description: table type,
logical sector size, GPT disk GUID, every partition with offset/size/type and
the free ranges inside the usable area.

### GPT integrity and metadata

The GPT reader verifies both the header CRC32 and the partition-entry-array
CRC32. If the primary header or entry array is corrupt, parsing falls back to
the backup GPT header/entries at the end of the disk. A protective MBR entry
(`0xEE`) is never treated as a real MBR partition, so a GPT with both copies
broken does not silently degrade into a bogus MBR disk.

GPT metadata can be preserved through layouts:

- root option `disk-guid` sets/keeps the disk GUID (otherwise it is derived
  from `seed`);
- per-partition option `partition-attributes` (decimal or `0x...` 64-bit
  value) sets the GPT attribute bits (`gpt-attributes` is accepted as an
  alias);
- `layout export` writes `disk-guid` and `partition-attributes`, so a
  rebuild keeps them unchanged. Template mode inherits the template disk GUID,
  partition GUIDs and attribute bits unless overridden.

MBR layouts also support per-partition `mbr-bootable: true` (active flag
`0x80`) and `mbr-logical: true` (or `logical: true`). When logical partitions
are present the builder creates the extended partition entry (`0x05`) and a
valid EBR chain, one EBR sector immediately before each logical partition; up
to 3 primary partitions plus 128 logical partitions are allowed. Without
logical partitions the limit remains 4 primary partitions. `layout export`
preserves both flags (`mbr-bootable`, `mbr-logical`).

### Sector sizes

MBR and GPT accept root option `sector-size` (`512` default, `1024`, `2048` or
`4096`). Partition offsets/sizes and total are rounded to the chosen logical
sector size; GPT headers, entry arrays, backup copy and protective MBR are all
written at the corresponding LBAs. A 4Kn GPT image is auto-detected by
`image.disk` (protective MBR `EE` + `EFI PART` header at LBA1 = 512/1024/2048/
4096). A 4Kn MBR has no on-disk marker for the logical sector size, so the
library accepts an explicit size via `DiskImage.TryParse(data, 4096, out disk)`
(and `TryParse(ImageData, 4096, ...)`); the default auto parser assumes 512.
In scripts set the override before loading:

```text
set container disk.sector-size 4096
load disk-4kn.img
```

`inspect` and `layout export` accept `--sector-size=4096` as well:

```text
inspect --sector-size=4096 disk-4kn.img
layout export disk-4kn.img layout.yaml --sector-size=4096
```

### Repartitioning and adding partitions

`layout export disk.img disk.yaml` preserves the disk table options (`table`,
`total`, `sector-size`/`block-size`) and each partition's offset, size and
table-specific options (`mbr-type`, `type-guid`, `bsd-type`, `atari-id`, ...).
The exported layout can be edited and rebuilt:

```text
layout export old.img layout.yaml
# edit layout.yaml: move/resize/add/remove partitions or change the table
layout validate layout.yaml
build layout.yaml new.img
```

Filesystem partitions are exported as editable directories (the same policy as
other filesystems); raw/unknown partitions are exported as immutable blobs.
Use `layout export old.img layout.yaml --raw` to keep every partition as an
immutable byte-for-byte blob (safer for repartitioning filesystem partitions).
`layout validate` performs a dry run of the disk builder (table options,
sector size, overlap, metadata reservation, limits) without writing the image.

```text
layout export old.img layout.yaml --raw
layout export old-4kn.img layout.yaml --sector-size=4096
```

The rebuild creates a new disk image from the layout and partition contents.
A partition may be moved, enlarged (zero-padded) or added in free space; a raw
blob that does not fit into the new partition size is rejected, and growing a
filesystem requires the corresponding filesystem option (for example
`fs-size`).

### Template mode (compact move/resize/add/remove)

For an existing disk the layout may name it with `options.template` instead of
exporting every partition to blobs. Omitted existing partitions are preserved
automatically, and gap areas outside the regenerated table/partitions are
copied from the template image (including MBR boot code):

```yaml
schema: 1
format: disk
options: { template: old.img }
children:
  - { name: p0, offset: 2097152 }              # move, keep size and data
  - { name: p1, size: 6291456 }                # grow, preserve existing bytes + zero pad
  - { name: p2, offset: 16777216, size: 2097152,
      kind: raw, content: { file: extra.bin } } # add (new partition)
  - { name: p3, remove: true }                 # remove an existing partition
```

- A child whose `name` matches a template partition updates it in place:
  `offset`/`size` are optional (omitted values keep the template values);
  without `content` the original bytes are copied (truncated or zero-padded
  when resizing). With `content` the new bytes replace the old ones.
- A new child needs `offset` (or is placed after the current partitions using
  `align`) and either content or an explicit `size` (zero-filled).
- The table type, logical sector size (`sector-size`/`block-size`) and table
  options are taken from the template; requesting a different `table` is
  rejected. Existing `mbr-type`, GPT GUIDs, `bsd-type`, `sun-type`,
  `dvh-type`, `atari-id` and `pc98-type` values are preserved unless overridden
  in the child.
- Template mode works for all supported tables; MBR/GPT are the main target for
  move/resize/add. `layout validate` also validates template layouts.
- For GPT template layouts the original disk GUID, partition GUIDs, type GUIDs
  and attribute bits are preserved; `disk-guid` may override the disk GUID.
  For MBR template layouts the original boot code, bootable and logical flags
  are preserved and the EBR chain is regenerated.

### Direct editing commands (loaded MBR/GPT disk)

After `load disk.img` the `disk` command edits the loaded table directly and
moves/copies the partition data, without exporting a layout:

```text
disk add p2 2M
disk add p2 2M offset=14M file=payload.bin attributes=0x40
disk add log2 2M logical=true mbr-type=0x07
disk resize p0 6M
disk move p0 2M
disk remove p1
store new.img all disk
```

Sizes/offsets use the layout syntax (bytes, `0x...` hex, or `K`/`M`/`G`
suffixes). Commands work on a loaded `mbr` or `gpt` disk; other tables report
an error and should use `layout export` or `options.template`.

- `disk add <name> <size> [offset=...] [align=...] [file=...] [type options...]`
  creates a partition. Without `offset` it takes the first aligned free range
  inside the usable area (default `align` is 1MiB); MBR logical placement also
  reserves the EBR sector before the partition. Without `file` the partition is
  zero-filled; with `file` the file bytes are copied and the rest is zeroed
  (size may be `auto`). MBR options: `mbr-type`, `mbr-bootable`/`bootable`,
  `mbr-logical`/`logical`. GPT options: `type-guid`, `partition-guid`,
  `partition-attributes`/`attributes`/`gpt-attributes`; a new GPT partition
  gets a random partition GUID when none is given. MBR partition names are not
  stored on disk, so the session names the new node `partitionN`.
- `disk resize <name> <size>` keeps `min(old, new)` bytes of the partition;
  growth zero-fills the new tail, shrink truncates the partition slot.
- `disk move <name> <offset>` copies the partition bytes to a new sector-aligned
  offset, keeping its size.
- `disk remove <name>` drops the table entry and rebuilds the table (the old
  data bytes remain in the free area, like `fdisk delete`).
- GPT disk/partition/type GUIDs and attributes, MBR boot code, bootable and
  logical flags, and the EBR chain are preserved/regenerated automatically.
  Pending filesystem edits (`file`/`dir`/`rm`/...) are written into the moved or
  resized partition on `store`.
- Commands can be chained; each updates the loaded raw image and plan nodes.
  The disk size is not changed (use a layout to create/grow the disk). A newly
  added partition stays an opaque `Unknown` node until the result is reloaded.

Defaults and per-table options:

- `mac` — `block-size` (default 512; power of two 512..65536),
  `mac-type` per child (default `Apple_UNIX_SVR2`), `mac-status` per child
  (entry status flags, default `0x33`; bit `0x8` is bootable), `mac-free-name`
  (name for `Apple_Free` gaps, default `Extra`). The partition map covers
  the disk with `Apple_Free` gap entries; up to 1024 partitions. Status flags
  and a custom free-gap name are exported and preserved by rebuilds/templates.
- `bsd` — `bsd-type` per child (default 7 = 4.2BSD); up to 16 partitions.
- `sun` — `sun-type` per child (default `0x83`); up to 8 partitions. Root
  options `sun-heads` and `sun-sectors` (both 1..65535) set the physical
  geometry explicitly; without them geometry is derived from the greatest
  common divisor of partition start sectors and factored into heads/sectors.
  `total` is rounded up to full cylinders (`heads * sectors` sectors each).
  The label geometry read from an image is exported (`sun-heads`/`sun-sectors`)
  and preserved by template rebuilds.
- `dvh` — `dvh-type` per child (default 3 = raw); up to 14 user partitions.
  The volume-header and whole-volume entries are generated automatically.
- `amiga` — up to 128 partitions. Cylinder geometry is derived from the GCD of
  partition starts and sizes; partition names are stored as 31-byte BSTRs.
- `atari` — `atari-id` per child (default `LNX`, 3 alphanumeric characters);
  up to 12 partitions in AHDI/ICD mode (4 primary + 8 ICD; ICD ids require one
  of `BGM`, `GEM`, `LNX`, `SWP`, `RAW`). XGM extended mode is used
  automatically with more than 12 partitions or with root option
  `atari-xgm: true`; it supports 1..3 primary partitions plus 1..64 logical
  partitions (`atari-xgm-primary: N` picks the primary count for a plain
  layout; `atari-logical: true` marks logical children on export/template).
  Each ARS sector is placed immediately before its logical partition and the
  `XGM` chain entry is generated automatically. Root options
  `atari-bsl-start` and `atari-bsl-count` preserve the Boot Sector Layout
  range (both set together); neither may overlap a partition.
- `pc98` — `pc98-heads` (default 8), `pc98-sectors` (default 17),
  `pc98-type` per child (default `0x20E2`); up to 16 partitions. A partition
  ending exactly at the first sector of a cylinder cannot be encoded.
- `aix` — up to 16 contiguous LVs. Metadata occupies sectors 0..113 (sector 7
  LVM record, sector 1 VGDA, sector 2 LVD, sectors 18..81 PVD, sectors 82..113
  LV names). Partition starts/sizes must align to a derived power-of-two
  physical-partition size and fit into 1016 PPs.

See [build_plan.md](build_plan.md) for the layout syntax.

## Limitations

- Repartitioning is available through layout export/template → rebuild and
  through direct `disk add/remove/resize/move` commands on a loaded MBR/GPT
  image. Direct commands keep the disk size fixed; use a layout to grow the
  disk. Resizing a raw partition to a smaller slot in layout mode requires a
  matching smaller content blob (or template mode without `content`, which
  truncates).
- Layout export/rebuild preserves GPT disk/partition/type GUIDs and attribute
  bits; arbitrary GPT entry ordering beyond the exported child order is not
  modelled.
- MBR logical partitions use one EBR sector immediately before each logical
  partition, so a logical partition whose previous sector is occupied by
  another partition is rejected. Extended MBR type is written as `0x05`.
- Free-range output in `inspect` is exact for GPT; for the other tables it
  reserves a small fixed metadata area at the start (APM map entries, AIX
  sectors 0..113, Amiga first 16 blocks, one sector for the rest).
- A 4Kn MBR image needs an explicit sector-size override when parsing (there is
  no on-disk sector-size marker); GPT 4Kn is auto-detected.
- A BSD disklabel inside an MBR slice (`0xA5`) is exposed recursively by the
  pipeline when the slice is inspected, but it is not flattened into the
  top-level partition list.
- Amiga RDB uses 512-byte blocks (the usual Amiga hard-disk layout).
- PC-98 geometry is not stored in the partition entries; the common
  `8 heads / 17 sectors` layout is preferred, with a small candidate list for
  other geometries.
- AIX support covers contiguous logical volumes only (the same subset as the
  Linux `aix` partition parser); fragmented LVs are not exposed.
- SGI volume-directory boot files are not exposed as extra partitions.
- Atari XGM chains support at most 64 ARS/ logical partitions and each ARS is
  placed immediately before its logical partition (one reserved sector).
- IBM zSeries DASD/VTOC is not included (s390-specific geometry/labels).

## Verification

- `NyaFsTests/DiskTablesTests.cs` covers synthetic APM (512 and 2048 block
  sizes), BSD disklabel, Sun VTOC, SGI DVH, Amiga RDB, Atari AHDI/ICD/XGM,
  PC-98, AIX LVM, APM partition drop and nested BSD in an MBR slice.
- `NyaFsTests/DiskTableBuildTests.cs` builds fresh images for every table and
  parses them back, including APM 2048-byte blocks, Atari ICD, GPT 4Kn
  auto-detection, MBR 4Kn explicit sector size, layout export/rebuild with a
  moved and an added partition, GPT CRC validation with backup fallback,
  disk-guid/partition-attributes preservation, MBR logical partitions (EBR
  chain), inspect layout output and error paths.
- `NyaFsTests/DiskCommandTests.cs` covers direct loaded-image commands:
  GPT move/resize/add/remove chain, auto free-gap placement, MBR logical
  add/move/resize/remove with boot code, validation errors leaving the plan
  unchanged, filesystem edits preserved through move/resize, and rejection of
  non-MBR/GPT tables.
- `NyaFsTests/DiskTableFinishTests.cs` covers the Atari XGM writer (13
  partitions, root XGM entry, ARS chain, data), Atari BSL preservation,
  export/rebuild and template mode; Sun explicit geometry (`sun-heads`/
  `sun-sectors`) export/rebuild/template and invalid geometry rejection; APM
  `mac-status` and `mac-free-name` preservation through export/rebuild/template.
- Real Sun and SGI labels generated by util-linux `sfdisk` 2.41 were parsed
  successfully as an external check; generated Mac/BSD/Sun/SGI DVH/Amiga/Atari
  images are recognized by GNU Parted 3.6 (`parted print`).
