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
