# Amlogic burn image and resource image

## `*.burn.img` (`aml_sdc_burn`)

All little-endian.

Header (0x40 bytes):

| Offset | Field |
| --- | --- |
| `0x00` | magic `0xEDB1F006` (SD burn) or `0xFC7962A5` (encrypted package) |
| `0x04` | version (`2`) |
| `0x08` | header checksum/CRC (not validated) |
| `0x0C` | total image size |
| `0x18` | item count |
| `0x40` | item table |

Item record (0x240 bytes each):

| Offset | Field |
| --- | --- |
| `0x00` | item type (0..N-1) |
| `0x04` | flags (e.g. `0xFE` for sparse boot/rootfs) |
| `0x10` | `u64` data offset |
| `0x18` | `u64` data size |
| `0x20` | command name[32] (`USB`, `PARTITION`, `VERIFY`, `ini`, `conf`) |
| `0x120` | target name[32] (`DDR`, `UBOOT_COMP`, `bootloader`, `boot`, `rootfs`, ...) |

A typical Armbian image has 12 items: `USB/DDR`, `USB/UBOOT_COMP`,
`ini/aml_sdc_burn`, `conf/platform`, then `PARTITION`/`VERIFY` pairs for
`bootloader`, `resource`, `boot`, `rootfs`.

The encrypted package variant (`aml_upgrade_package_enc.img`, magic
`0xFC7962A5`) has 19 items and adds `BOOT`/`recovery` Android boot images,
`UBOOT`/`UBOOT_ENC`, `dtb/meson1` + `_ENC`, `PARTITION _aml_dtb`,
`PARTITION bootloader` and `conf/keys`. `boot`/`recovery` are AMLSECU
images; the separate `NyaFsAmlogicEncrypted` plugin decrypts them.

`VERIFY` payloads are ASCII `sha1sum <hash> <name>`. `boot`/`rootfs` payloads
are Android sparse images; `resource` is an `AML_RES!` image.

## `AML_RES!` resource image

Header (0x40):

| Offset | Field |
| --- | --- |
| `0x00` | `u32` crc |
| `0x04` | `u32` version (1/2) |
| `0x08` | `AML_RES!` |
| `0x10` | `u32` image size |
| `0x14` | `u32` item count |
| `0x18` | `u32` alignment |
| `0x40` | item table |

Item (0x40):

| Offset | Field |
| --- | --- |
| `0x00` | magic `0x27051956` |
| `0x08` | `u32` size |
| `0x0C` | `u32` data offset |
| `0x10` | `u32` end |
| `0x14` | `u32` next |
| `0x18` | `u32` data CRC |
| `0x1C` | `u8` index, `u8` nums, `u8` type, `u8` compression |
| `0x20` | name[32] (`bootup`, `bootup_720`, ...) |

Data is usually a BMP (or JPEG) logo.
