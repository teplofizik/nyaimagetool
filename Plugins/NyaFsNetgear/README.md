# NyaFsNetgear

Netgear router firmware reader (`image.netgear`, aliases `netgear`, `chk`,
`netgear-chk`, Priority 105). Read-only.

## Formats

| Variant | Header | Payload |
|---|---|---|
| `chk` | magic `*#$^` (`0x2A23245E`), header length, board id, kernel/rootfs lengths and checksums | kernel + rootfs |
| `img` | ASCII `device:...` / `version:...` / `region:...` header (WNDR3700 family) | uImage (optional) + SquashFS (`sqsh`/`hsqs`) |

CHK fields (big-endian): header length `@4`, kernel checksum `@16`, rootfs
checksum `@20`, kernel length `@24`, rootfs length `@28`, image checksum `@32`,
header checksum `@36`, board id `@40`. Data follows the header.

The plugin exposes `kernel` and `rootfs` children; the pipeline then detects
uImage/gzip/SquashFS. For IMG images the rootfs is exposed even when its
`squashfs` header is wrapped/encrypted; if a uImage precedes the rootfs (e.g.
factory images with uImage + SquashFS), it is exposed as `kernel` too.

## Material / sources

All formats are publicly documented; the plugin contains no vendor keys,
encryption/decryption routines or embedded firmware.

- OpenWrt `firmware-utils/src/mkchkimg.c` (CHK header layout):
  https://github.com/openwrt/firmware-utils/blob/master/src/mkchkimg.c
- OpenWrt 23.05.5 WNDR3700 factory IMG (text IMG + uImage/SquashFS):
  https://downloads.openwrt.org/releases/23.05.5/targets/ath79/generic/openwrt-23.05.5-ath79-generic-netgear_wndr3700-squashfs-factory.img
- OpenWrt 23.05.5 WNDR4700 factory IMG:
  https://downloads.openwrt.org/releases/23.05.5/targets/apm821xx/nand/openwrt-23.05.5-apm821xx-nand-netgear_wndr4700-squashfs-factory.img
- Netgear WNDR3700 V1.0.16.98 NA IMG (vendor image, kept in the external test
  corpus, not in this repository):
  https://kb.netgear.com/27201/WNDR3700-WNDR37AV-Firmware-Version-1-0-16-98

## Validation

- Real WNDR3700 V1.0.16.98 NA IMG (Netgear text IMG).
- Real OpenWrt 23.05.5 WNDR3700 / WNDR3700 v2 / WNDR3700 v4 / WNDR4700 IMG
  images (rootfs offsets and, when present, uImage kernel).
- Synthetic CHK kernel/rootfs and IMG kernel/uImage parsing.
- Tests: `NyaFsTests/NetgearTests.cs`; corpus files are optional and skipped
  when the external corpus is absent.
