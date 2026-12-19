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

## H22 layout (`layout=h22`)

Used by Ambarella H22 (SJCAM SJ8 Pro, AKASO Brave 8, Firefly X): magic
`0x66FC328A` is at +0 and `file_count` at +4; entries are 76 bytes
(`name[64]`, `length`, `offset`, `crc32`), the header area is padded to 6144
bytes and file payloads are padded to 2048 bytes; offsets are absolute from the
ROMFS start and CRC32 is checked.

## SJ10 layout (`layout=sj10`)

Used by SJCAM SJ10 Pro (`SJ10PRO_RTL_FWUPDATE_*.bin`): same magic/count first
words as H22, but entries are 268 bytes (`name[256]`, `length`, `offset`,
`crc32`) and the header area is padded to `0x22000` (2048 × 68) bytes; files
are padded to 2048 bytes. Auto-detected when the 64-byte-name layout does not
validate. The plugin exposes `AmbaRomfsImage.Layout` = `legacy`, `h22` or
`sj10`.

## In firmware

- Z-CAM E1: `part2` / `part3` (`DSP uCode`, fonts/warp tables).
- FiMi A3 camera: the decompressed `dsp.bin` (`orccode.bin`, `orcme.bin`,
  `default_binary.bin`) and `rom.bin` (`calib6.bin`, `cc*_Imx179`, ...).
