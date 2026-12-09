# MjolnFS (AT24C EEPROM filesystem)

MjolnFS is a small flat filesystem for AT24C04..AT24C512 EEPROMs, written for
Arduino/ESP boards by Saurav Sajeev (styropyr0/MjolnFS). It stores a FAT-like
table of up to 16 files and keeps file data contiguous.

- Plugin: `fs.mjolnfs` (aliases `mjolnfs`, `mjoln`, `mjoln-fs`, `at24c-fs`),
  **read/write**.
- Code: `Plugins/NyaFsMcuFs/MjolnFs{Image,Reader,Builder,FilesystemPlugin}.cs`.
- Reference: <https://github.com/styropyr0/MjolnFS>.

## Layout

```text
0x00  boot sector, 20 bytes:
        char signature[8]  "MjolnFS\0"
        u8   version       2
        u8   lastDataAddr[3]  little-endian, end of used data
        u8   pageSize      64 in images written by the reference `format()`
        u16  fileCount     little-endian, includes deleted entries
        u8   deleted       number of deleted entries
        u32  bytesInUse    little-endian, sum of live file sizes

0x14  FAT entry 0 (unused, 0xFF in a fresh image)
0x24  FAT entry 1: u8 startAddr[3] | u8 size[3] | char name[8] | u8 status | u8 pad
      FAT entry 2 ... entry fileCount (16 bytes each)

      data area starts at a chip-specific reserved offset and files are
      stored contiguously in FAT order.
```

`status` is `1` for a live file and `0` for a free/deleted entry. Deleted
entries keep their slot until the next mount, which defragments the data area.
There are no directories, no timestamps and no CRC; names are limited to
8 characters by the reference implementation.

Reserved data offset per chip size:

| EEPROM | Size | Data starts at |
| --- | --- | --- |
| AT24C04 | 512 | 136 |
| AT24C08 | 1024 | 256 |
| AT24C16 | 2048 | 496 |
| AT24C32 | 4096 | 916 |
| AT24C64 | 8192 | 1816 |
| AT24C128 | 16384 | 3016 |
| AT24C256 | 32768 | 4216 |
| AT24C512 | 65536 | 6016 |

## Usage

```text
inspect F:\NYAFS\Images\public\mcu\mjolnfs.bin
load    F:\NYAFS\Images\public\mcu\mjolnfs.bin
ls
export  F:\TEMP\out\mjolnfs

store F:\TEMP\out\mjolnfs.bin ramfs mjolnfs
```

The writer uses `FsSize` (`set ramfs size <n>`) and defaults to 4096 bytes
(AT24C32). The size must be one of 512, 1024, 2048, 4096, 8192, 16384, 32768 or
65536 bytes. The writer accepts at most 16 files, names up to 8 bytes, and
checks that the files fit the data area. `tohex` can be used to emit Intel HEX
for an EEPROM programmer.

## Samples

- `NyaFsTests/Fixtures/mjolnfs/mjolnfs-4k.bin` — 4096 B AT24C32 image generated
  by the original `MjolnFs` library (compiled on the host with a fake
  `Wire`/EEPROM). Contents:
  - `hello` — `Hello MjolnFS!`
  - `note.txt` — 100 bytes of text
  - `empty` — 0 bytes
  - `data.bin` — 350 bytes of text
- Corpus: `public/mcu/mjolnfs.bin` (same image).
- Tests: `NyaFsTests/MjolnFsTests.cs`.
