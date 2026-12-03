# NyaFsRockchip

Rockchip firmware containers and loaders:

- `image.rkfw` (aliases `rkfw`) — RKFW update image (RKFW header + RKBoot
  `MiniLoaderAll.bin` + RKAF partition table). Read/write.
- `image.rkboot` (aliases `rkboot`, `rk-boot`, `miniloader`, `miniloaderall`) —
  RKBoot / MiniLoaderAll loader. Read-only.
- `image.rknano` — RKnano firmware (RF-4950 and similar). Read-only.

## RKBoot (`image.rkboot`)

Little-endian packed header (0x66 bytes):

| Offset | Field |
|---|---|
| `0x00` | u32 tag: `BOOT` (`0x544F4F42`) or `LDR ` (`0x2052444C`) |
| `0x04` | u16 header size |
| `0x06` | u32 version |
| `0x0A` | u32 merge version |
| `0x0E` | u16 year, u8 month/day/hour/minute/second |
| `0x15` | u32 support chip (ASCII like `B013`) |
| `0x19` | u8 471 count, u32 table offset, u8 entry size |
| `0x1F` | u8 472 count, u32 table offset, u8 entry size |
| `0x25` | u8 loader count, u32 table offset, u8 entry size |
| `0x2B` | u8 sign flag (`S`), u8 rc4 flag, u8 reserved[57] |

Entry (0x39 bytes): u8 size, u32 type, UCS2[20] name, u32 data offset, u32 data
size, u32 delay.

The last four bytes hold the loader CRC: MSB-first CRC32, polynomial
`0x04C10DB7`, init 0, no final XOR (the rkdeveloptool variant). The plugin
verifies it, reports version/merge/chip/release time/flags, and exposes every
entry as a lazy child (`FlashData`, `FlashBoot`, `rk30usbplug`, DDR init, ...).

Validated on a real RK3188 loader extracted from the `yk976-rk3188` tablet
firmware (`rk976-rk3188-test.img`): tag `BOOT`, version `0x213`, chip `B013`,
release 2014-03-05, four entries, CRC ok.

## RKFW priority

`NyaFsRockchipCompositeImagePlugin.Priority` is 120: RKFW/RKAF magic must win
over heuristic layout plugins, otherwise an RKFW image whose header embeds an
`mtdparts=` string can be mistaken for a raw SPI flash dump (the loader itself
starts with `BOOT`, not `RKFW`, so the magic is only at offset 0).

## Samples

- RKFW sample `rk976-rk3188-test.img` (archive.org); its `MiniLoaderAll.bin` is the RKBoot sample. Spec: https://github.com/rockchip-linux/rkdeveloptool (`RKBoot.h/.cpp`, `crc.cpp`). Tests: `RockchipTests`, `RkbootTests`.
