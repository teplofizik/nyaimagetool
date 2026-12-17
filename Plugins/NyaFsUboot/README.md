# NyaFsUboot

U-Boot helper plugin for NyaImageTool: reads, edits and creates U-Boot environment images.

The environment is kept as an ordered `key=value` list. Binary images are parsed
with CRC32 verification and written back with a recalculated CRC32, preserving the
source sector size, number of copies and header layout (4-byte CRC, optional
flags byte/u32).

## First-class `load` / `store`

The plugin also registers a composite image format `env`, so a binary environment
is recognised by the normal pipeline:

```
load F:\NYAFS\Images\vendor-raw\whats-env.bin
inspect F:\NYAFS\Images\vendor-raw\whats-env.bin
env get bootcmd
env set bootdelay 5
store F:\TEMP\env-new.bin all env
```

After `load`, the `env` commands edit the loaded build plan; `store` (with or
without `all env`) writes the CRC-correct environment. An untouched `load` +
`store` round-trips byte-for-byte.

## Commands

```
env load <file>              # parse a binary env image (CRC32 checked)
env save <file>              # write the current env as a binary image
env new [size]               # start an empty env (default 64K, e.g. env new 128K)
env list                     # print all key=value entries
env get <key>                # print one value
env set <key> <value>        # add or replace a value (quote values with spaces)
env unset <key>              # remove a key
env import <textfile>        # replace entries from a key=value text file
env export <textfile>        # write the entries as a key=value text file
env size <size>              # set sector size (64K, 128K, 0x10000, ...)
env layout <offset> <flags>  # header layout: offset 4/5/8 and flags value
env redundant on|off         # write one or two copies
```

`env import` ignores empty lines and lines starting with `#`.

## Examples

Edit a real environment and write it back:

```
env load F:\NYAFS\Images\vendor-raw\whats-env.bin
env get bootcmd
env set bootdelay 5
env set bootcmd "run setargs_nand boot_normal"
env save F:\TEMP\env-new.bin
```

Create one from text:

```
env new 128K
env import F:\TEMP\env.txt
env save F:\TEMP\env.bin
```

`env.txt`:

```
bootdelay=1
bootcmd=run boot
```

## Layouts

| data offset | header |
|---|---|
| 4 | `crc32` then `key=value...` (non-redundant) |
| 5 | `crc32`, one flags byte, then `key=value...` |
| 8 | `crc32`, u32 flags, then `key=value...` |

Redundant images use two sectors of `region size` bytes; each sector has its own
CRC and flags. The loader recognises `crc32` with the standard reflected CRC32
polynomial (`0xEDB88320`), i.e. the same value as `crc32(0, data, len)` in U-Boot.

## STM32MP boot image

`image.stm32image` (aliases `stm32`, `stm32image`, `stm32imagev2`, `stm32mp`)
read-only plugin in this assembly parses U-Boot `mkimage` `stm32image` V1
(0x100-byte header) and `stm32imagev2` (0x200-byte header) images: validates
`STM2`, header version, reserved fields and payload bounds, reports load/entry/
checksum/option or extension fields, verifies the payload byte-sum checksum and
exposes the payload as a lazy `payload` child. See `docs/stm32.md`; tests
`NyaFsTests/Stm32ImageTests.cs`.

## Additional mkimage boot images

The same assembly provides read-only plugins for the following U-Boot
`mkimage` bootloader containers. Each validates header fields/checksums where
present, reports header metadata in `inspect`, and exposes the payload as a
lazy `payload` child:

- `image.imx` (`imx`, `imximage`, `imx-image`, `imx-boot`) - Freescale/NXP i.MX
  IVT V1/V2 DCD-mode boot images (`entry - header_base` payload offset);
- `image.kwb` (`kwb`, `kwbimage`, `mvebu-image`) - Marvell MVEBU
  Kirkwood/Dove/Armada V0/V1 headers with header byte checksum and payload
  32-bit checksum; SATA sector size auto-detected from data checksum;
- `image.socfpga` (`socfpga`, `socfpgaimage`, `socfpgaimage_v1`,
  `altera-socfpga`) - Cyclone V/Arria V and Arria 10 preloaders with `AS01`
  header, header byte checksum and trailing CRC-32;
- `image.omapimage` (`omapimage`, `omap`, `omap-spl`) - TI OMAP CHSETTINGS TOC
  + little-endian GP header, payload at `0x208`;
- `image.gpimage` (`gpimage`, `keystone-gp`, `ti-gp`) - TI Keystone 8-byte
  big-endian GP header (payload size and load address).

- `image.imx8` (`imx8image`, `imx8`, `imx8-ahab`, `imx8-container`, `imx8qm`,
  `imx8qx`) - NXP i.MX8QM/QXP HAB boot containers (`flash_header_v3_t`, tag
  `0x87`, one or two containers, boot image entries with SHA-256/384/512 hash
  verification, lazy image children); see `docs/imx8.md`;
- `image.imx` handles `imx8mimage` IVT V3 (`0x41`) as well as i.MX V1/V2.

See `docs/uboot-images.md` for fields, limits and the mkimage 2025.10 fixture
generation commands; tests `NyaFsTests/UbootMkimageTests.cs` and
`NyaFsTests/Imx8Tests.cs`.

## Generic uImage + trailing SquashFS

`UbootRootfsPlugin` (`image.uimage-rootfs`, aliases `uimage-squashfs`,
`uimage-rootfs`, `uboot-rootfs`, Priority 10) recognizes a legacy uImage
followed by a SquashFS rootfs and exposes `kernel` and `rootfs`. It is a
generic fallback below vendor plugins (priority >=100 still win when they
match); covers raw OpenWrt factory images such as D-Link DIR-825 C1 and custom
uImage+SquashFS images. See `docs/router-firmware.md`; tests
`UImageRootfsTests`.

## Samples

- FIT/uImage samples from OpenWrt images and board SDKs; corpus FIT images. Tests: `UbootFormatTests`, `UbootEnvImageTests`, `FitSignerTests`.
- STM32MP V1/V2 fixtures generated with U-Boot `mkimage` 2025.10 in
  `NyaFsTests/Fixtures/uboot/` (`Stm32ImageTests`).
- i.MX V1/V2/V3, KWB V0/V1, SoCFPGA V0/V1, OMAP, GP and IMX8 HAB container
  fixtures generated with U-Boot `mkimage` 2025.10 (`UbootMkimageTests`,
  `Imx8Tests`).
