# NyaFsMcuImage

Read-only readers for MCU firmware containers:

- `image.uf2` (aliases `uf2`/`uf2-format`/`rp2040-uf2`) — UF2 (USB Flashing
  Format): a sequence of 512-byte blocks (`UF2\n`, magic `0x9E5D5157`, target
  address, payload size, block number, family/MD5 flags). The payloads are
  assembled by target address into `firmware.bin`; gaps are filled with `0xFF`.
  Options: `blocks`, `base`, `size`, `flags`, `family`, `md5`.
- `image.ihex` (aliases `ihex`/`intel-hex`/`ihx`/`hex-image`) — Intel HEX text
  (`:llaaaatt...cc`), including extended segment/linear address records (02/04)
  and start address records (03/05). The data records are assembled into
  `firmware.bin`; gaps are filled with `0xFF`. Options: `records`, `base`,
  `size`, `entry`.
- `image.esp32` (aliases `esp32`/`espressif`/`esp32-image`/`esp-idf`) — ESP32
  firmware image (`0xE9` magic, 24-byte extended header, 8-byte segment
  headers, checksum byte, optional 16-byte-aligned SHA-256). Segments are
  exposed as lazy children (`segment0_0x3c130020.bin`); merged flash dumps get
  the 4 KiB-aligned nested app as `image@0x10000`. Options: entry, chip-id,
  SPI fields, SHA-256, segment table. Validated on InkTavla ESP32-S3 e-ink
  calendar firmware (v1.2.0) and its merged `firmware-full.bin`.
- `image.dfu` (aliases `dfu-suffix`/`lpc-dfu`/`lpcdfu`) — DFU firmware
  container: standard 16-byte DFU 1.1 suffix (`UFD`, VID/PID/bcdDevice/bcdDFU,
  CRC32 without final XOR) and/or 16-byte LPC43xx DFU prefix (`1A 3F` or
  `DA FF` + block count, block count = payload/512+1). Strips the wrapper and
  exposes the payload as lazy child `firmware.bin`, so HackRF `.dfu` (raw
  Cortex-M), Airspy `.bin.hdr`, PlutoSDR `.dfu` (FIT image) and U-Boot env
  `.dfu` are detected recursively. Options: layout, payload offset/size, VID,
  PID, bcd-device, bcd-dfu, CRC, LPC blocks. See `docs/sdr.md`.
- `image.cpu-firmware` (aliases `cpu`/`cpu-firmware`/`baremetal`/`firmware-arch`)
  — heuristic detector for headerless CPU firmware. Recognizes ARM Cortex-M
  exception vector tables (`stm32-compatible`, `xip-flash`, RAM-resident,
  flash-at-zero), classic ARM32 vectors, AArch64 entry branch + prologue,
  RISC-V reset jumps / SP setup, MIPS SP setup (LE/BE), PowerPC reset branch +
  prologue (LE/BE) and AVR JMP vectors. Reports `confidence` (`strong` or
  `weak`), `arch`, `family`, `endian`, `load`, `entry`/`entry-offset`, `stack`,
  `thumb`, `vectors` in `inspect`. Weak matches are prefixed
  `Candidate (weak heuristics)` and show partial signatures as a possible
  architecture instead of `Unknown`. Detection-only (no children); Priority -10
  so real containers always win. Validated on Amazfit Bip `.fw` (strong,
  RAM-resident Cortex-M) and Allwinner B5300 RISC-V bootstrap; see
  `docs/cpu-firmware.md`. Tests: `CpuFirmwareTests`.

`tohex` is a command plugin for producing Intel HEX from any raw image
(handy after `store ... ramfs mpfs2|smartfs`).

Both are container readers: `firmware.bin` goes through the normal pipeline
(ELF, ARM64 `Image`, uImage, ...). The source is never modified; `store`
passes the original file through unchanged.

## Usage

```
inspect firmware.uf2
load firmware.uf2
extract firmware.uf2 firmware.bin out.bin

inspect app.hex
load app.hex all ihex

# raw image -> Intel HEX (16-byte records, type 04 above 64 KiB)
tohex firmware.bin firmware.hex 0x08000000
```

## Samples

- Any RP2040 `.uf2` (e.g. MicroPython releases) or Intel HEX file; synthetic tests in `NyaFsTests/McuImageTests.cs`.
