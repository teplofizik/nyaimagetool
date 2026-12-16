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

Defaults and per-table options:

- `mac` — `block-size` (default 512; power of two 512..65536),
  `mac-type` per child (default `Apple_UNIX_SVR2`). The partition map covers
  the disk with `Apple_Free` gap entries; up to 1024 partitions.
- `bsd` — `bsd-type` per child (default 7 = 4.2BSD); up to 16 partitions.
- `sun` — `sun-type` per child (default `0x83`); up to 8 partitions. Geometry
  is derived from the greatest common divisor of partition start sectors;
  `total` is rounded up to full cylinders.
- `dvh` — `dvh-type` per child (default 3 = raw); up to 14 user partitions.
  The volume-header and whole-volume entries are generated automatically.
- `amiga` — up to 128 partitions. Cylinder geometry is derived from the GCD of
  partition starts and sizes; partition names are stored as 31-byte BSTRs.
- `atari` — `atari-id` per child (default `LNX`, 3 alphanumeric characters);
  up to 12 partitions (4 AHDI + 8 ICD). ICD entries require one of `BGM`, `GEM`,
  `LNX`, `SWP`, `RAW`.
- `pc98` — `pc98-heads` (default 8), `pc98-sectors` (default 17),
  `pc98-type` per child (default `0x20E2`); up to 16 partitions. A partition
  ending exactly at the first sector of a cylinder cannot be encoded.
- `aix` — up to 16 contiguous LVs. Metadata occupies sectors 0..113 (sector 7
  LVM record, sector 1 VGDA, sector 2 LVD, sectors 18..81 PVD, sectors 82..113
  LV names). Partition starts/sizes must align to a derived power-of-two
  physical-partition size and fit into 1016 PPs.

See [build_plan.md](build_plan.md) for the layout syntax.

## Limitations

- Repartitioning is a layout export → edit → rebuild workflow, not an in-place
  table edit of the existing file. Resizing a raw partition to a smaller slot
  requires a matching smaller content blob.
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
- IBM zSeries DASD/VTOC is not included (s390-specific geometry/labels).

## Verification

- `NyaFsTests/DiskTablesTests.cs` covers synthetic APM (512 and 2048 block
  sizes), BSD disklabel, Sun VTOC, SGI DVH, Amiga RDB, Atari AHDI/ICD/XGM,
  PC-98, AIX LVM, APM partition drop and nested BSD in an MBR slice.
- `NyaFsTests/DiskTableBuildTests.cs` builds fresh images for every table and
  parses them back, including APM 2048-byte blocks, Atari ICD, GPT 4Kn
  auto-detection, MBR 4Kn explicit sector size, layout export/rebuild with a
  moved and an added partition, and error paths.
- Real Sun and SGI labels generated by util-linux `sfdisk` 2.41 were parsed
  successfully as an external check; generated Mac/BSD/Sun/SGI DVH/Amiga/Atari
  images are recognized by GNU Parted 3.6 (`parted print`).
