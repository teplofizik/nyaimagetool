# U-Boot bootloader image containers

In addition to legacy uImage/FIT/env handling, `Plugins/NyaFsUboot` ships
read-only plugins for several bootloader images produced by U-Boot's `mkimage`
`-T <type>`. They all expose the payload as a lazy `payload` child while
validating header bounds/checksums, so nested uImage/FIT/DTB/kernel detection
works normally.

```text
inspect u-boot.imx
extract u-boot.imx payload u-boot.bin
inspect u-boot.kwb
```

## Supported image types

| Plugin format | Aliases | Header / detection |
|---|---|---|
| `imx` (`image.imx`) | `imx`, `imximage`, `imx-image`, `imx-boot`, `imx8mimage`, `imx8m`, `imx8m-boot` | Freescale i.MX IVT V1 (`0xB1` barker), V2 (`0x40`) and i.MX8M V3 (`0x41`), DCD mode; see [imx8.md](imx8.md) |
| `imx8` (`image.imx8`) | `imx8image`, `imx8`, `imx8-ahab`, `imx8-container`, `imx8qm`, `imx8qx` | NXP i.MX8QM/QXP HAB boot container (`flash_header_v3_t`, tag `0x87`), one or two containers; see [imx8.md](imx8.md) |
| `kwb` (`image.kwb`) | `kwb`, `kwbimage`, `mvebu-image` | Marvell MVEBU/Kirkwood/Dove/Armada main header V0/V1 |
| `socfpga` (`image.socfpga`) | `socfpga`, `socfpgaimage`, `socfpgaimage_v1` | Altera/Intel SoCFPGA preloader V0 (Cyclone V/Arria V) / V1 (Arria 10), `AS01` at `0x40` |
| `omapimage` (`image.omapimage`) | `omapimage`, `omap`, `omap-spl` | TI OMAP 512-byte CHSETTINGS TOC + little-endian GP header |
| `gpimage` (`image.gpimage`) | `gpimage`, `keystone-gp`, `ti-gp` | TI Keystone 8-byte big-endian GP header (payload size + load address) |
| `stm32image` (`image.stm32image`) | `stm32`, `stm32image`, `stm32imagev2`, `stm32mp` | STM32MP V1/V2 (see [stm32.md](stm32.md)) |

## Details and limits

- **IMX.** V1 derives the payload offset from `entry - (dcd_ptr_ptr - 0x14)`;
  V2/V3 (IVT version byte `0x40` for i.MX53/6/7, `0x41` for i.MX8M
  `imx8mimage`) use `entry - ivt_self` and read `boot_data.start/size/plugin`
  at `boot_data_ptr`. `inspect` reports version, entry, load address, payload
  offset/size, DCD pointer, plus V1 `dcd-pointer-pointer`/`barker` or V2/V3
  `ivt-self`/`boot-data-pointer`/`boot-data-size`. The child `payload` starts at
  the computed offset and includes the trailing alignment/CSF padding (the
  original exact input size is not stored in the header). Plugin-mode images
  (`boot_data.plugin != 0`) are not detected; DCD commands are not decoded.
  For i.MX8M specifics see [imx8.md](imx8.md).
- **KWB.** V0/V1 header size, block id (i2c/spi/nand/sata/pcie/uart/sdio),
  source/destination/exec addresses, endianness and flags are reported. The
  header byte checksum and the 32-bit LE sum of the payload (the 4 bytes after
  the data) are verified; `data-size = blocksize - 4`. SATA images store
  `srcaddr` in sectors of an unknown power-of-two size (512..32 KiB) and the
  parser selects the sector size whose payload checksum matches. V0 extension
  and binary subheaders are reported by count but not decoded; V1 optional
  headers are skipped via `headersz`.
- **SoCFPGA.** Header at `0x40`: validation word `0x31305341`, version-specific
  fields (V0 12-byte header with program length in u32 units; V1 20-byte header
  with byte length and entry offset), header byte checksum and trailing
  MSB-first PBL CRC-32 (polynomial `0x04C11DB7`). `payload` covers bytes
  `[0, program-length-4)` (header stays embedded at `0x40`).
- **OMAP GP / Keystone GP.** OMAP expects the standard little-endian CHSETTINGS
  TOC (`section_offset=0x40`, `section_size=12`, `section_key=0xC0C0C0C1`) and
  GP header at `0x200`; payload starts at `0x208` and its length is
  `gp_size - 8`. Byteswapped OMAP images are not supported. Keystone GP has no
  magic: detection requires `big-endian payload_size == file_length - 8` and a
  plausible aligned load address; payload starts at offset 8.

All plugins are read-only (no rebuilding) and parse images up to 64 MiB (IMX,
KWB, OMAP, GP) or 4 MiB (SoCFPGA).

## Verification

Fixtures under `NyaFsTests/Fixtures/uboot/` were generated with U-Boot
`mkimage` 2025.10 from a small 4018-byte payload (`PAYLOAD-START-1234` followed
by zeros):

- `imx-v1.imx.gz` - `mkimage -T imximage -n cfg -e 0x87800000 -d payload`;
  cfg = `BOOT_FROM sd` (defaults to required `IMAGE_VERSION`);
- `imx-v2.imx.gz` - same with cfg `IMAGE_VERSION 2` / `BOOT_FROM sd` (payload
  offset `0xC00`, trailing 4 KiB pad);
- `kwb-v0.kwb.gz` - `mkimage -T kwbimage -n cfg` with `BOOT_FROM spi`;
- `kwb-v1.kwb.gz` - same with `VERSION 1` / `BOOT_FROM spi`;
- `socfpga-v0.sfp.gz` - `mkimage -T socfpgaimage -d payload`;
- `socfpga-v1.sfp.gz` - `mkimage -T socfpgaimage_v1 -d payload -e 0x100`;
- `omapimage.omap.gz` - `mkimage -T omapimage -a 0x402f0400 -e 0x402f0400 -d payload`;
- `gpimage.gp.gz` - `mkimage -T gpimage -a 0xc100000 -e 0xc100000 -d payload`;
- `imx8m.imx.gz` / `imx8-two.imx8.gz` - i.MX8M IVT V3 and two-container HAB
  image (see [imx8.md](imx8.md)).

Tests `NyaFsTests/UbootMkimageTests.cs` (5):
- IMX V1/V2 header/payload offsets, options, child payload window and truncated
  rejection;
- KWB V0/V1 header fields, both checksums, payload, corrupt payload rejection
  and bad header checksum reporting;
- SoCFPGA V0/V1 lengths/checksums/CRC, payload, bad CRC/header reporting;
- OMAP and GP payload extraction, options, bad GP magic rejection;
- `ImageInspector` detection of all five formats.
`NyaFsTests/Stm32ImageTests.cs` covers STM32MP V1/V2 separately.
`NyaFsTests/Imx8Tests.cs` covers i.MX8M IVT V3 and the HAB boot container
(`image.imx8`); see [imx8.md](imx8.md).
