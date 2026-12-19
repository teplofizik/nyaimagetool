# Smartwatches and calendar devices

Two container formats used by open public firmware in these categories are
implemented:

## Garmin smartwatches — `image.garmin-gcd`

Plugin project `Plugins/NyaFsGarmin`; format `.GCD` v100 (`GARMIN` magic,
u16 LE version 100, 4-byte-header record stream: checksum, filler, main header,
text, descriptor types/data, XOR-obfuscated firmware chunks, end `0xFFFF`).
Descriptor fields identify firmware id/size/xor key/hwid/version/load address;
blocks are decrypted and exposed as children (`fw0_0x052b.bin`, ...).
Reference: `rbran/gcd-rs` (MIT). Real Fenix 5X / sensor hub GCDs are in
`private/vendor-raw/`; tests `GarminTests`. Older `.rgn` files are not yet
implemented.

### Older Garmin RGN — `image.garmin-rgn`

Same plugin project (`NyaFsGarminRgnPlugin`): `KpGr` + u16 LE version 100;
records `u32 size + u8 type + payload` (`D` data version, `A` app
version/builder/date/time strings, `R` region id/delay/size/data). Regions are
exposed lazily and nested RGN payloads (region 14 `fw_all.bin`) are detected
recursively. Real sample `garmin-d2rgn.rgn` (app 2.00, 1999-10-25) has outer
RGN → nested RGN → 2,093,056-byte regional firmware. Reference: `jack898/rgntool`.

### Amazfit Bip (old)

Public Amazfit Bip `.fw` images (e.g. `ES_11516A_MrPostman.fw`,
`private/vendor-raw/amazfit-bip-mrpostman.fw`) are raw ARM Cortex-M code
loaded at `0x20000000` (initial SP `0x20009800`, reset `0x200004a5`); no
container header. They are detected by `image.cpu-firmware` as
`arm-cortex-m` / `ram-resident`. `.res` starts with `NERES*` and `.ft` with
`NEZK` (offset-table resource packages); those are not parsed yet.

## ESP32 calendar/IoT devices — `image.esp32`

Plugin in `Plugins/NyaFsMcuImage`; magic `0xE9`, 24-byte ESP32 extended header
(segment count, SPI mode/size/freq, entry address, WP pin, chip id, revision
range, hash-appended flag), 8-byte segment headers (`load_addr u32, len u32`),
segment data, checksum byte, optional 16-byte-aligned SHA-256. Segments are
exposed as children; in merged bootloader + partition table + app dumps the
4 KiB-aligned nested application image is exposed as `image@0x<offset>`.

Real sample: `inktavla-firmware.bin` and `inktavla-firmware-full.bin` from the
open-source InkTavla ESP32-S3 e-ink calendar firmware (v1.2.0): 6 segments,
entry `0x40375edc`, chip id 9 (ESP32-S3), SHA-256 verified; merged full image
contains bootloader image at 0 and app at `0x10000` (1,959,616 bytes).
Tests: `Esp32Tests`.
