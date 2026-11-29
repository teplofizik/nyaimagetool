# NyaFsAndroid

Android image containers used by Rockchip/MediaTek/Qualcomm firmware and OTA
packages: sparse images and the dynamic-partition `super.img`.

## Plugins

- `image.sparse` (aliases `simg`, `android-sparse`) — Android sparse image
  (`0xED26FF3A`). Expands raw/fill/don't-care/CRC32 chunks and exposes
  `disk.img`, so ext4/F2FS/FAT/SquashFS detection works as usual.
- `image.super` (aliases `android-super`, `lpm`, `dynamic-partitions`) —
  Android dynamic-partition container. Parses the LP geometry and metadata
  (v10.0/10.1/10.2), validates the SHA-256 checksums, and exposes every
  logical partition (`system_a`, `vendor_a`, ...) as a child.

Read-only. Sparse re-packing and `lpmake`-style super rebuilding are not
implemented.

## Usage

```
inspect system.img
load.sub system.img disk.img
export extracted

inspect super.img
load.sub super.img system_a
export system
```

The HY300 (RK3326) and most Android 10+ devices use exactly this pair:
`super.img` is often stored as a sparse image, so `inspect super.img` first
expands it and then shows the logical partitions.

## Notes

- Sparse images above 2 GiB are recognized but not expanded (the tool works
  with byte arrays for this plugin).
- Super partitions with a single linear extent are exposed as a lazy window;
  very large partitions (system/vendor) are read straight from the source.
  Zero extents are supported; extents on a second physical device are reported
  as unsupported.
- Checksums: sparse image/chunk CRC32, LP geometry/header/table SHA-256.

See `FORMAT.md`.
