# Fullhan HUFH recovery ROM

Source: decompiled `m_firmware_backup` in
<https://github.com/pavliha/fh8852v201-dump/> (KEVIEW H43, FH8852V201).
The camera writes `<sdcard>/<product>_recovery.rom`.

All integers are little-endian.

## Header (0x220 bytes)

| Offset | Size | Field |
| --- | --- | --- |
| `0x000` | 4 | magic `HUFH` (`0x48465548`) |
| `0x004` | 4 | version (`0xA0000001` in the reference) |
| `0x008` | 4 | header CRC32, computed over `0x000..0x21F` with this field zeroed |
| `0x00C` | 12 | build date string (`202408141435`) |
| `0x018` | 4 | firmware version number (parsed from `V1.14.48`) |
| `0x01C` | 4 | partition count hint |
| `0x020` | 16 | product name (e.g. `P05H`) |
| `0x030` | 16 | flash type string (`flash`) |
| `0x040` | — | unused to `0x21F` |

## Partition table (8 × 0x38 at `0x220`)

| Entry offset | Size | Field |
| --- | --- | --- |
| `+0x00` | 8 | name (`uboot`, `kernel`, `appfs`, …) |
| `+0x08` | 32 | MTD device (`/dev/mtd0`) |
| `+0x28` | 4 | flash offset |
| `+0x2C` | 4 | size |
| `+0x30` | 4 | partition version |
| `+0x34` | 4 | valid flag (1 = present) |

Unused entries are zero-filled. The backup normally contains only
`uboot`, `kernel` and `appfs` (`custom`/`config` are skipped).

## Data

- Starts at `0x3E0` (immediately after the table) or `0x400` when padded.
  The parser chooses the offset from the file size
  (`start + sum(valid sizes) + 4 == length`).
- Partitions are stored sequentially in table order; each entry's in-ROM
  offset is computed from the preceding valid entries.
- Last 4 bytes: CRC32 of the concatenated data area.

The CRC32 is the standard reflected polynomial (`0xEDB88320`, init/final
`0xFFFFFFFF`), same as zlib.

## Plugin

`NyaFsHufhPlugin` (`image.hufh`) exposes each valid partition as a lazy
`ContainedImage`; nested uImage/SquashFS/JFFS2 is detected by the usual
plugins. Read-only.
