# Android sparse and super images

## Sparse image

Little-endian header (28 bytes):

| Offset | Field |
| --- | --- |
| `0x00` | magic `0xED26FF3A` |
| `0x04` | major version (1) |
| `0x06` | minor version (0) |
| `0x08` | file header size (28) |
| `0x0A` | chunk header size (12) |
| `0x0C` | block size |
| `0x10` | total blocks |
| `0x14` | total chunks |
| `0x18` | image CRC32 (0 = none) |

Chunk header (12 bytes): `u16 type`, `u16 reserved`, `u32 blocks`,
`u32 total_size` (header + payload).

| Type | Meaning |
| --- | --- |
| `0xCAC1` | raw: `blocks * block_size` bytes follow |
| `0xCAC2` | fill: one `u32 LE` value repeated |
| `0xCAC3` | don't care: output zeros |
| `0xCAC4` | CRC32 of the expanded data so far (`u32 LE`) |

Chunks are expanded sequentially. `image_checksum`, when non-zero, is the CRC32
of the whole expanded image.

## super.img (LP metadata)

Layout:

```
0x0000  reserved (4 KiB)
0x1000  LpMetadataGeometry (primary)
0x2000  LpMetadataGeometry (backup)
0x3000  metadata slot 0
...     metadata slots 1..N-1
...     backup metadata slots
...     logical partition data
```

Geometry (52 bytes): magic `0x616C4467`, `struct_size` (52), SHA-256 checksum
(32), `metadata_max_size`, `metadata_slot_count`, `logical_block_size`.
The checksum covers the struct with the checksum field zeroed.

Metadata slot offset = `0x3000 + slot * metadata_max_size`. The backup copy is
at `0x3000 + metadata_max_size * slot_count + slot * metadata_max_size`.

Metadata header:

| Offset | Field |
| --- | --- |
| `0x00` | magic `0x414C5030` |
| `0x04` | major (10) |
| `0x06` | minor (0/1/2) |
| `0x08` | header size (128 for <1.2, 256 for 1.2) |
| `0x0C` | SHA-256 header checksum (field zeroed) |
| `0x2C` | tables size |
| `0x30` | SHA-256 tables checksum |
| `0x50` | partition table descriptor |
| `0x5C` | extent table descriptor |
| `0x68` | group table descriptor |
| `0x74` | block-device table descriptor |

Descriptor: `u32 offset` (relative to end of header), `u32 entries`,
`u32 entry_size`.

- Partition (52): `name[36]`, `attributes`, `first_extent`, `num_extents`,
  `group_index`.
- Extent (24): `u64 num_sectors`, `u32 target_type` (0 linear, 1 zero),
  `u64 target_data`, `u32 target_source`.
- Group (48): `name[36]`, `flags`, `u64 maximum_size`.
- Block device (64): `u64 first_logical_sector`, `u32 alignment`,
  `u32 alignment_offset`, `u64 size`, `partition_name[36]`, `flags`.

Partition data offset = `target_data * 512`. Partitions with `attributes & 2`
get the slot suffix (`_a` for slot 0). Disabled partitions (`& 8`) are exposed
but marked. All checksums are SHA-256, validated on read.

## Android OTA payload (CrAU)

```
0x00  magic "CrAU"
0x04  u64 BE version (1 or 2)
0x0C  u64 BE manifest_size
0x14  u32 BE metadata_signature_size (version >= 2 only)
0x18  DeltaArchiveManifest protobuf (manifest_size bytes)
      metadata signature blob (metadata_signature_size bytes)
      operation data blobs
```

Header size is 20 bytes for version 1 and 24 bytes for version 2. Data offsets
in install operations are relative to the first byte after the manifest and
metadata signature.

`DeltaArchiveManifest` fields (protobuf): `block_size = 3`, `signatures_offset =
4`, `signatures_size = 5`, `minor_version = 12`, `partitions = 13`,
`max_timestamp = 14`, `dynamic_partition_metadata = 15`, `partial_update = 16`,
`security_patch_level = 18`.

`PartitionUpdate`: `partition_name = 1`, `filesystem_type = 4`,
`old_partition_info = 6`, `new_partition_info = 7` (`size`, `hash`),
`operations = 8`, `version = 17`.

`InstallOperation`: `type = 1`, `data_offset = 2`, `data_length = 3`,
`src_extents = 4`, `dst_extents = 6`, `data_sha256_hash = 8`.
`Extent`: `start_block = 1`, `num_blocks = 2`.

Supported operations for reconstruction: `REPLACE` (0), `REPLACE_BZ` (1),
`MOVE` (2), `ZERO` (6), `DISCARD` (7), `REPLACE_XZ` (8). Operations that need
the old partition (`SOURCE_COPY`, `SOURCE_BSDIFF`, `BROTLI_BSDIFF`, `PUFFDIFF`,
`ZUCCHINI`, `LZ4DIFF_*`) are parsed but not applied; such partitions are not
exposed as children.

## Android imgdata (IMGDATA!)

Qualcomm/LG bootloader splash container (`IMGDATA!`), found inside
`bootloader-*.img` (Nexus 5 `imgdata` image, some LG devices).

Header (little-endian):

| Offset | Field |
| --- | --- |
| `0x00` | magic `IMGDATA!` (8 bytes) |
| `0x08` | version/unknown (u32, usually 1) |
| `0x0C` | file count (u32) |
| `0x10` | padding A (u32) |
| `0x14` | padding B (u32) |

Then `file_count` entries of 40 bytes:

| Offset | Field |
| --- | --- |
| `0x00` | name[16], NUL padded |
| `0x10` | width (u32) |
| `0x14` | height (u32) |
| `0x18` | screen X (u32) |
| `0x1C` | screen Y (u32) |
| `0x20` | data offset (u32, relative to the file) |
| `0x24` | RLE size (u32, multiple of 4) |

Image data is a byte RLE stream of 4-byte runs: `count`, `red`, `green`,
`blue`; a run repeats the RGB colour `count` times. The sum of all run counts
must equal `width * height` (an image may have `width = height = 0`, in which
case it is disabled/empty). Data offsets are usually 512-byte aligned and the
first payload starts at 0x400.

## Qualcomm/LG bootloader (BOOTLDR!)

Little-endian header:

| Offset | Field |
| --- | --- |
| `0x00` | magic `BOOTLDR!` (8 bytes) |
| `0x08` | image count (u32) |
| `0x0C` | payload start offset (u32) |
| `0x10` | payload size (u32, sum of image sizes) |

Then `image count` entries of 68 bytes:

| Offset | Field |
| --- | --- |
| `0x00` | name[64], NUL padded |
| `0x40` | image size (u32) |

Images are stored sequentially starting at the payload offset. `payload size`
is the sum of all image sizes (the file may contain trailing bytes). The Nexus 5
`hhz20h` bootloader uses 6 entries (`sbl1`, `tz`, `rpm`, `aboot`, `sdi`,
`imgdata`) at payload offset 0x200.

## Qualcomm QCDT

Little-endian header:

| Offset | Field |
| --- | --- |
| `0x00` | magic `QCDT` |
| `0x04` | version (1, 2 or 3) |
| `0x08` | number of device entries |

Entries follow the header; their size depends on the version:

| Version | Entry fields | Size |
| --- | --- | ---: |
| 1 | platform, variant, soc_revision, offset, size | 20 |
| 2 | platform, variant, subtype, soc_revision, offset, size | 24 |
| 3 | platform, variant, subtype, soc_revision, pmic0..3, offset, size | 40 |

`offset` is absolute from the file start and points at a flattened device tree
(`D0 0D FE ED`); `size` is the DTB length. Entries may share the same DTB.
Old MSM boot images store this table as a separate `dt.img` (or append it to
`boot.img`); the plugin handles standalone QCDT images.

## MediaTek LK image

Little-endian 512-byte header (`union lk_hdr` from MediaTek/u-boot):

| Offset | Field |
| --- | --- |
| `0x000` | magic `0x58881688` |
| `0x004` | payload size (u32, excludes the 512-byte header) |
| `0x008` | name[32] |
| `0x028` | load address (u32) |
| `0x02C` | mode (u32) |
| `0x200` | payload |

The payload follows immediately; the partition image may be padded after it.
The magic is the `LK_PART_MAGIC` value from `tools/mtk_image.h`.

## D-Link DIR-600M C1 firmware

Header starts with `DIR600M`; the useful fields are a build date string at
`0x1A` and the file name `router.img`. The first LZMA-alone stream starts at
`0x47`; the payload contains 28 consecutive streams, each a standard 13-byte
LZMA-alone header (`5D 00 00 80 00`, u64 uncompressed size) and compressed data.
The streams are the GoAhead/VWS web UI pages (HTML/JS/CSS), ~893 KB total after
decompression. Stream boundaries can be found by the next `5D 00 00 80 00`
marker; the last stream runs to EOF.

## D-Link DWR-956 release image

The `support.d-link.ru` DWR-956 `.bin` starts with an LZMA-alone stream and
contains a raw SquashFS rootfs later in the file:

| Offset | Field |
| --- | --- |
| `0x00` | LZMA-alone header (`5D 00 00 80 00`, u64 uncompressed kernel size) |
| `0x0D` | LZMA-compressed kernel payload |
| variable | padding, then raw SquashFS (`hsqs`) rootfs |

For 4.0.1 the rootfs is at `0x320000` (7,231,275 bytes); for 3.0.3 at
`0x2d0000`. The decompressed kernel begins with a 4-byte header and a MIPS
payload; it is exposed as `kernel.bin`. The plugin opts out of generic LZMA
unpacking via `DetectBeforeCompression`, so the trailing SquashFS is not lost.

### DWR-953 / DWR-956 variants

DWR-953 4.0.1 uses the same container as DWR-956: LZMA kernel at 0 and raw
SquashFS at `0x300000` (6,364,101 bytes in the sample). The plugin reports the
shared format as `image.dlink-rtl` with aliases for both model numbers.

## D-Link DWR-921 release image

The 4.0.2 release is a legacy uImage at 0 followed by a raw SquashFS rootfs:

| Offset | Field |
| --- | --- |
| `0x00` | uImage magic `27 05 19 56` |
| `0x0C` | payload size (BE) |
| `0x10` | load address |
| `0x14` | entry point |
| `0x1F` | compression (3 = LZMA) |
| `0x20` | name `DWR_921` |
| `0x40` | compressed kernel payload |
| `0x1B0000` | raw SquashFS rootfs (`hsqs`) |

The plugin exposes the whole uImage as `kernel` and the trailing SquashFS as
`rootfs`; core legacy/squashfs detection handles both children.

DIR-400 (`DIR400A1_FW103B09beta06.bin`) follows the same LZMA-at-0 layout with
a big-endian SquashFS (`sqsh`) at `0x90000`. The scanner also found DWR-953
3.0.2 and 4.0.1 and DWR-956 3.0.3/4.0.1 with this layout.
