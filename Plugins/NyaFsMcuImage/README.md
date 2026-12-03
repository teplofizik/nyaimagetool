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
```

## Samples

- Any RP2040 `.uf2` (e.g. MicroPython releases) or Intel HEX file; synthetic tests in `NyaFsTests/McuImageTests.cs`.
