# EepromFS (slot EEPROM filesystem)

EepromFS is a very small slot-based filesystem for AT24C-style EEPROMs on
Arduino/ESP/RP2040, from slviajero (used by the tinybasic IoT interpreter).

- Plugin: `fs.eepromfs` (aliases `eepromfs`, `eeprom-fs`, `slotfs`,
  `slviajero-eepromfs`), **read/write**.
- Code: `Plugins/NyaFsMcuFs/EepromFs{Image,Reader,Builder,FilesystemPlugin}.cs`.
- Reference: <https://github.com/slviajero/EepromFS>.

## Layout

The EEPROM is split into `N` equal slots:

```text
0x00  'E' | u8 slot count | 2 reserved bytes
0x04  slot 1:
        name[12] (NUL-padded)
        byte 12 reserved
        u16 size (little-endian) @13
        byte 15 reserved
        byte 16 reserved/unused
        data @17 (max slot_size - 17)
      slot 2 ... slot N
```

`slot_size = (image_size - 4) / slot_count`; the tail after the last slot is
unused. There are no directories, no CRC and no timestamps. The library keeps
one root and one open read/one open write file; names are up to 12 bytes.

Detection requires the two header bytes after the magic and every slot's
reserved bytes to be zero, which `format()` guarantees. Firmware blocks that
merely start with `E` and contain printable strings are therefore rejected.

## Usage

```text
inspect F:\NYAFS\Images\public\mcu\eepromfs.bin
load    F:\NYAFS\Images\public\mcu\eepromfs.bin
ls
export  F:\TEMP\out\eepromfs

store F:\TEMP\out\eepromfs.bin ramfs eepromfs
```

Writer option: `set ramfs eepromfs.slots <n>` (default 8). The image size comes
from `set ramfs size <n>` / `FsSize`, or defaults to 4096 bytes. Each file must
fit one slot. `tohex` can be used for flashing the resulting `.bin`.

## Samples

- `NyaFsTests/Fixtures/eepromfs/eepromfs-4k.bin` — 4096 B, 8 slots, generated
  by compiling the original `EepromFS.cpp` with a fake Wire/EEPROM:
  - `hello.txt` — `Hello EepromFS!`
  - `config.bin` — 100 bytes (0x00..0x63)
  - `empty.txt` — 0 bytes
  - `big.bin` — 400 bytes
- Corpus: `public/mcu/eepromfs.bin` (same image).
- Tests: `NyaFsTests/EepromFsTests.cs`.
