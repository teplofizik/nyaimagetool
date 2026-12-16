# NyaFsAndroid

Android image containers used by Rockchip/MediaTek/Qualcomm firmware and OTA
packages: sparse images, the dynamic-partition `super.img`, and Android A/B OTA
payloads (`CrAU`).

## Plugins

- `image.android-dat` (aliases `android-dat`, `newdat`, `new-dat`,
  `transfer-list`, `sdat`) - Android block-OTA full image data
  (`system.new.dat.br` / `system.new.dat` + sibling `system.transfer.list`).
  Exposes the reconstructed raw partition as `<base>.img` using a lazy
  random-access store, so ext4/erofs/etc. are detected normally. Supports
  BBOTA v1..4 `new`/`zero`/`erase` commands, Brotli and raw data; incremental
  commands are reported as unsupported. The matching `archive.android-ota` ZIP
  archive plugin exposes synthetic `<base>.img` entries directly from OTA ZIPs.
  See `docs/androiddat.md`.
- `image.sparse` (aliases `simg`, `android-sparse`) - Android sparse image
  (`0xED26FF3A`). Expands raw/fill/don't-care/CRC32 chunks and exposes
  `disk.img`, so ext4/F2FS/FAT/SquashFS detection works as usual.
- `image.super` (aliases `android-super`, `lpm`, `dynamic-partitions`) — 
  Android dynamic-partition container. Parses the LP geometry and metadata
  (v10.0/10.1/10.2), validates the SHA-256 checksums, and exposes every
  logical partition (`system_a`, `vendor_a`, ...) as a child.
- `image.android-ota` (aliases `android-ota`, `android-update`, `ota`,
  `payload`, `cru`) — Android A/B OTA payload (`CrAU`, update_engine).
  Parses the protobuf `DeltaArchiveManifest`, exposes full-payload partitions
  (`kernel`, `root`, `system`, ...) as children, and applies `REPLACE`,
  `REPLACE_BZ`, `REPLACE_XZ`, `ZERO`, `DISCARD` and `MOVE` operations.
  Partition SHA-256 hashes are verified. Delta payloads that need the source
  partition (`SOURCE_COPY`, `SOURCE_BSDIFF`, `BROTLI_BSDIFF`, `PUFFDIFF`, ...)
  are reported but not reconstructed.
- `image.android-imgdata` (aliases `android-imgdata`, `imgdata`,
  `lg-imgdata`, `qualcomm-imgdata`) — Qualcomm/LG bootloader `IMGDATA!`
  splash container (Nexus 5, some LG devices). Lists each image's name,
  dimensions, screen position and RLE size, and exposes them as PNG children
  (`boot.png`, `charger.png`, ...). Read-only.
- `archive.android-ota` (aliases `android-ota-zip`, `ota-zip`,
  `android-zip`, `ota`, Priority 125) - Android OTA update ZIP containing
  `*.new.dat`/`*.new.dat.br` + matching `*.transfer.list` pairs. In addition to
  keeping the original ZIP entries visible, the archive exposes a synthetic
  `<partition>.img` entry (for example `system.img`, `vendor.img`) reconstructed
  in memory on demand; `archive list/load/extract update.zip system.img` works
  directly without unpacking the two files. Ordinary ZIPs are still handled by
  `archive.zip`; incremental transfer lists do not produce synthetic entries.
- `archive.google-factory` (aliases `google-factory`, `factory`, `google`,
  `nexus`, `pixel`, `fastboot`) — Google Nexus/Pixel factory-image ZIP.
  Detects the `flash-all`/`image-*.zip` bundle layout and flattens the nested
  `image-*.zip` into virtual entries (`image-....zip/boot.img`, ...), so the
  normal `archive list/load/extract` commands can address partitions directly.
  Read-only; the generic `archive.zip` still handles ordinary ZIPs.
- `image.bootldr` (aliases `bootldr`, `bootloader`, `qualcomm-bootloader`,
  `lg-bootloader`, `aboot`) — Qualcomm/LG `BOOTLDR!` bootloader container
  (Nexus 5, some LG devices). Exposes the internal images (`sbl1`, `tz`, `rpm`,
  `aboot`, `sdi`, `imgdata`, ...) as children, so nested `IMGDATA!`/ELF/
  kernel detection works. Read-only.
- `image.qcdt` (aliases `qcdt`, `qualcomm-qcdt`, `dtb-table`) — Qualcomm
  QCDT device-tree table (v1/v2/v3, old MSM boot/dt images). Exposes each
  referenced FDT as `dtb0`, `dtb1`, ... and reports platform/variant/subtype/
  SOC revision/PMICs. Read-only.
- `image.mtk` (aliases `mtk`, `mediatek`, `lk-image`, `mtk-lk`) — MediaTek LK
  partition image (`0x58881688`): 512-byte header with name/load address/mode
  and payload; exposes `lk.bin`. Read-only.
- `image.dlink-dir600m` (aliases `dir600m`, `dir-600m`, `dlink-dir600m`) —
  D-Link DIR-600M C1 web-UI firmware: `DIR600M` header (date, `router.img`)
  followed by 28 LZMA-alone streams; each decompressed page is exposed as
  `stream00.bin` ... `stream27.bin`. Read-only.
- `image.dlink-rtl` (aliases `dlink-rtl`, `dlink-lzma`, `dwr956`,
  `dwr-956`, `dwr953`, `dwr-953`) — D-Link RTL LZMA release image
  (DWR-953/DWR-956, DIR-400): LZMA-alone kernel + raw SquashFS rootfs
  (`hsqs` or big-endian `sqsh`) at a fixed offset; exposes `kernel.bin` and
  `rootfs`. Read-only.
- `image.dlink-dwr921` (aliases `dwr921`, `dwr-921`, `dlink-dwr921`) — D-Link
  DWR-921 release image: legacy uImage kernel + raw SquashFS rootfs; exposes
  `kernel` and `rootfs`. Read-only.
- `image.spd-pac` (aliases `spd-pac`, `pac`, `unisoc-pac`, `spreadtrum-pac`) -
  Spreadtrum/Unisoc PAC download-mode package: 0x84C header with product and
  firmware version, `FA FF FA FF` signature, then 0xA14-byte entries (id, name,
  version, size, flags, absolute data offset, load addresses). Entries are
  exposed as lazy children, so a 250 MB PAC opens instantly. Truncated PACs
  (header downloaded on its own) still parse and are flagged. Read-only.
- `image.nb0` (aliases `nb0`, `nokia-nb0`, `fih-nb0`) - Nokia/FIH `.nb0`
  firmware: u32 entry count + 64-byte entries (lo/hi offset and size, name[48]);
  entries exposed as lazy children. Header-less format: selected by the `.nb0`
  extension and validated by the "last entry ends at EOF" rule. Read-only.
- `image.dhtb` (aliases `dhtb`, `samsung-dhtb`) - Samsung DHTB boot
  container (SM-T280 class): 512-byte header with `DHTB`+version, SHA-256 and
  payload size, then an `ANDROID!` boot image; vendor trailer preserved and
  reported. Payload is exposed as `boot`. Read-only.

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

inspect payload.bin
load payload.bin
ls /

inspect imgdata.img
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
- Checksums: sparse image/chunk CRC32, LP geometry/header/table SHA-256,
  OTA partition SHA-256.
- OTA partitions are materialized in memory; partitions above 1 GiB are
  reported but not exposed as children.
- IMGData PNGs are generated in `GetImages`; PNG children are metadata-level
  (the current `load` pipeline has no PNG reader).

See `FORMAT.md`.

## Samples

- DHTB: real SM-T280 `boot.img` (fw atlas on archive.org); PAC: `archive.org/details/flyiq436files` (`IQ436_SW_20140315_SW10_FLY.pac`); Nexus 5 bootloader/imgdata dumps; AOSP full/delta OTA payloads (`private/vendor-raw/ota-*-payload.bin`). Tests: `DhtbTests`, `PacTests`, `BootldrTests`, `AndroidOtaTests`, ...
