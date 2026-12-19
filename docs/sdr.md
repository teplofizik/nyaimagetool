# SDR device firmware

Firmware containers found on common software-defined-radio devices. Most SDR
firmware is either a standard container already supported by NyaImageTool or a
raw CPU image recognized by `image.cpu-firmware`; the missing wrapper was the
DFU container used by HackRF, Airspy and Analog Devices PlutoSDR.

## New plugin: `image.dfu`

Implemented in `Plugins/NyaFsMcuImage` (`DfuImage.cs` +
`NyaFsDfuPlugin.cs`), aliases `dfu-suffix`, `lpc-dfu`, `lpcdfu`, Priority 115
(above FIT/Zynq 100 so the wrapper is stripped before nested detection).
Read-only; exposes one lazy child `firmware.bin` for the stripped payload.

### Standard DFU 1.1 suffix (last 16 bytes)

| Offset in suffix | Field |
|---|---|
| `0` | u16 LE `bcdDevice` |
| `2` | u16 LE `idProduct` |
| `4` | u16 LE `idVendor` |
| `6` | u16 LE `bcdDFU` (`0x0100`) |
| `8` | ASCII `"UFD"` |
| `11` | u8 suffix length (`16`) |
| `12` | u32 LE CRC32 over all bytes except these last 4 (reflected `0xEDB88320`, init `0xFFFFFFFF`, **no final XOR**) |

The CRC is validated; files with a broken suffix are rejected. Seen on:
HackRF `.dfu`, PlutoSDR `pluto.dfu` / `boot.dfu` / `uboot-env.dfu` (Analog
Devices VID `0x0456`, PID `0xb673`).

### LPC43xx DFU prefix (first 16 bytes)

Two variants seen in released tools:

- `1A 3F <u16 blocks> 00 00 00 00 00 00 00 00 FF FF FF FF`
  (HackRF `.dfu`, Airspy `.bin.hdr`);
- `DA FF <u16 blocks> FF FF FF FF FF FF FF FF FF FF FF FF`
  (current HackRF `firmware/dfu.py` variant).

`blocks = floor(payload bytes / 512) + 1` is validated. The prefix can appear
with or without a DFU suffix. Options: `layout=dfu-suffix|lpc-dfu|lpc-dfu+suffix`,
`payload-offset`, `payload-size`, `vid`, `pid`, `bcd-device`, `bcd-dfu`,
`crc`, `lpc-prefix=1a3f|daff`, `lpc-blocks`.

## Verified devices and samples

Public release artifacts downloaded 2026-12-19:

- **Analog Devices PlutoSDR** (`analogdevicesinc/plutosdr-fw` release `v0.40`):
  - `pluto.frm` (14,545,543 B) and `pluto.dfu` (14,545,526 B) are FIT images
    (`d0 0d fe ed`); `image.fit` already extracts `linux_kernel@1`,
    gzip `ramdisk@1` (cpio), `fdt@1..3` and `fpga@1`. `pluto.dfu` is a FIT
    image plus the 16-byte DFU suffix, so `image.dfu` now wraps it and exposes
    `firmware.bin` → `fit`.
  - `boot.frm` (772,025 B) and `boot.dfu` (639,912 B) are Xilinx Zynq boot
    images (`image.zynq`: `fsbl.elf`, `u-boot.elf`); `boot.dfu` is the same
    plus DFU suffix and is now stripped by `image.dfu` → child `zynq`.
  - `uboot-env.dfu` (131,088 B) = 128 KiB U-Boot environment (CRC
    `0x596f990a`, 51 entries) + DFU suffix; `image.dfu` strips it and the
    built-in `image.env` parser shows `firmware.bin [env]` with 51 entries.
- **HackRF One / Pro / Jawbreaker / rad1o**
  (`greatscottgadgets/hackrf` release `v2026.01.3`):
  - `hackrf_one_usb.bin` (45,720 B) is a raw ARM Cortex-M firmware (initial
    SP `0x10087fe0`, entry `0x80d1`) — detected by `image.cpu-firmware` as
    `arm-cortex-m` / `flash-zero` with 9 core vectors.
  - `hackrf_one_usb.dfu` (45,784 B) = 16-byte LPC prefix (`1A 3F`, 90 blocks)
    + raw firmware payload (45,752 B) + DFU suffix (VID `0x1fc9`, PID `0x000c`,
    `bcdDFU` `0x0100`). `image.dfu` strips wrapper → `firmware.bin` strong
    `arm-cortex-m`. Pro/Jawbreaker/rad1o `.dfu` files follow the same layout
    (prefix block counts 78/75/141 verified).
  - `firmware-bin/*.bin` are raw Cortex-M images; CPLD `default.xsvf` and
    `praline_fpga.bin` are raw programmable-logic images (not a filesystem).
- **Airspy** (`airspy/airspyone_firmware` release `v1.0.0-rc10`):
  - `airspy_rom_to_ram.bin` (21,508 B) — raw Cortex-M firmware detected by
    `image.cpu-firmware` (SP `0x10091fe0`, entry `0x13a9`).
  - `dfuprog_airspy/iram_dfu_util_spiflash.bin.hdr` (13,468 B) — LPC DFU
    prefix (`1A 3F`, 27 blocks) + 13,452-byte Cortex-M payload; `image.dfu`
    strips prefix → `firmware.bin` strong `arm-cortex-m` / `xip-flash`
    (load `0x10000000`, entry `0x10000129`).
- Other SDR families: RTL-SDR dongles have no user-flashable firmware image
  (EEPROM/ROM only); LimeSDR gateware is raw Altera `.rbf`/FPGA bitstreams
  without a container; USRP firmware `.hex` is handled by `image.ihex`;
  SDRplay firmware is embedded in the driver/not distributed as a standalone
  image; KiwiSDR/SDR-card images are ordinary disk/filesystem images.

## Corpus and tests

Corpus samples (`private/vendor-raw/`):
`sdr-hackrf-one-usb.dfu`, `sdr-hackrf-one-usb.bin`, `sdr-airspy-spiflash.hdr`,
`sdr-airspy-rom-to-ram.bin`, `sdr-uboot-env.dfu`, `sdr-pluto.dfu`.

`NyaFsTests/DfuTests.cs`: synthetic suffix/prefix/both layouts and `DA FF`
variant, payload extraction/options/tree, bad CRC and bad prefix rejection,
and real HackRF, Airspy, U-Boot-env and PlutoSDR samples (including nested
FIT / env detection) when present in the corpus.
