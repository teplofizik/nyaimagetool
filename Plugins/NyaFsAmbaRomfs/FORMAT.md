# Ambarella ROMFS format

Ambarella's `rom_fw` filesystem (used by AmbaRTOS / the Ambarella SDK). It is a flat
table of blobs, unrelated to the Linux `-rom1fs-` filesystem.

## Layout

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0x0000 | 4 | file count (LE) |
| 0x0004 | 4 | magic `0x66FC328A` (LE) |
| 0x0008 | 2040 | `0xFF` padding |
| 0x0800 | 128 × count | file entries |
| pad | | entry area padded to 2048 |
| data | | file payloads |

File entry (128 bytes, LE):

| Offset | Size | Meaning |
|-------:|-----:|---------|
| 0x00 | 116 | file name, NUL-padded (no directories) |
| 0x74 | 4 | data offset, relative to the partition start |
| 0x78 | 4 | data length |
| 0x7C | 4 | magic `0x2387AB76` |

Padding rule: `padded(x) = x + 2048 - (x % 2048)`, i.e. a file whose length is an
exact multiple of 2048 is followed by another full 2048 bytes of padding.

## Properties

- No directories, symlinks, device nodes, hard links.
- No permissions, uid/gid, timestamps or xattrs.
- Little-endian, unlike Linux romfs (big-endian, `-rom1fs-`).

## In firmware

- Z-CAM E1: `part2` / `part3` (`DSP uCode`, fonts/warp tables).
- FiMi A3 camera: the decompressed `dsp.bin` (`orccode.bin`, `orcme.bin`,
  `default_binary.bin`) and `rom.bin` (`calib6.bin`, `cc*_Imx179`, ...).
