# NyaFsHufh

Fullhan IP-camera **recovery ROM** (`HUFH`), the SD-card firmware backup
produced by Fullhan SDK cameras (e.g. KEVIEW H43 / FH8852V201, file
`<product>_recovery.rom` such as `P05H_recovery.rom`).

The format was documented from the decompiled vendor `m_firmware_backup` in
<https://github.com/pavliha/fh8852v201-dump/>.

## Plugin

- `image.hufh` (aliases `hfuh`, `fullhan`, `fullhan-recovery`) — read-only.

Header layout (little-endian, 0x220 bytes):

| Offset | Field |
| --- | --- |
| `0x00` | magic `HUFH` (`u32 0x48465548`) |
| `0x04` | version `0xA0000001` |
| `0x08` | header CRC32 over the first 0x220 bytes (field zeroed) |
| `0x0C` | build date string |
| `0x18` | firmware version (from `V1.14.48`) |
| `0x1C` | partition count hint |
| `0x20` | product name (16 bytes) |
| `0x30` | flash type (`flash`) |

Then an 8-entry partition table (0x38 bytes each): name[8], MTD device[32],
flash offset, size, version, valid flag. The raw MTD copies follow at `0x3E0`
(or `0x400` when padded), concatenated in table order, with a trailing CRC32.

## Usage

```
inspect P05H_recovery.rom
load.sub P05H_recovery.rom appfs
export extracted
```

The partitions are exposed by name (`uboot`, `kernel`, `appfs`); the normal
pipeline detects uImage, SquashFS, JFFS2, etc. inside them. Header and data
CRC32 are reported as `(valid)` / `(invalid)` but not regenerated — the image
is read-only.

## Notes

- The recovery ROM is created by the camera, not distributed by the vendor, so
  real samples are rare. The parser was validated against synthetic fixtures
  (including one in the regression corpus).
- Both the unpadded (`0x3E0`) and 0x400-aligned data layouts are accepted; the
  file size selects the right one.

## Samples

- Fullhan SDK recovery ROM: https://github.com/pavliha/fh8852v201-dump (`P05H_recovery.rom`). Tests: `HufhTests`.
