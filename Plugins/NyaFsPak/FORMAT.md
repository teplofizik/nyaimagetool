# Reolink / Swann PAK firmware

Reolink cameras and NVRs (and Swann devices built on the same SDK) ship
firmware as a single `.pak` file with a section table followed by the raw
sections. The format has two revisions: 32-bit offsets and 64-bit offsets.
Everything is little-endian.

## Header (32-bit)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x00 | u32 | magic `0x32725913` — bytes `13 59 72 32` |
| 0x04 | u32 | CRC32 of the image (see below) |
| 0x08 | u32 | type (`0x2902` in the D400 sample) |

## Header (64-bit)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x00 | u64 | magic `0x32725913` |
| 0x08 | u64 | CRC32 |
| 0x10 | u64 | type |

The two revisions are told apart by the upper halves of the three `u64`
fields (bytes 4-7, 12-15, 20-23), which are zero for 64-bit images.

## Section records

`section_count` records of 64 bytes (32-bit) or 72 bytes (64-bit):

| Type | Meaning |
|------|---------|
| char[32] | name, NUL padded (`loader`, `ext`, `uitron`, `uboot`, `kernel`, `fs`, ...) |
| char[24] | version string (`v1.0.0.1`) |
| u32/u64 | absolute start offset |
| u32/u64 | length |

Unused slots have an empty name, a zero length and a start equal to the end of
the last section.

## MTD partitions

`section_count` records of 76 bytes:

| Type | Meaning |
|------|---------|
| char[32] | name |
| u32 | a (same as start for real partitions) |
| char[32] | MTD device (`/dev/mtd9`) |
| u32 | start |
| u32 | length |

Unused partitions use `0xFFFFFFFF` for `a`/`start` and a zero length.

## Header size and section count

The payload starts right after the header:

```
header_header = 12 (32-bit) | 24 (64-bit)
stride        = section_size + 76
header_size   = header_header + count * stride
first_section.start == header_size
```

so the section count does not have to be guessed:
`count = (first_section.start - header_header) / stride`. The sections must
then be non-overlapping and end at (or before) the end of the file.

## CRC32

Reflected CRC32 (poly `0xEDB88320`), computed as:

```
crc = crc32(0xFFFFFFFF, data[header_size .. EOF])
crc = crc32(crc, "\x02\x00\x00\x00")
crc = crc32(crc, section_table_bytes)
crc ^= 0xFFFFFFFF
```

This matches the stored value in the D400 sample.

## Example (`D400_136_20121001.zip`)

```
magic 0x32725913   type 0x2902   crc 0x3463a318   header 1552   32-bit
loader  32768      start 1552
ext     2728
uitron  875824     BCL1 (Novatek) blob
uboot   265384
(kernel) 1526507   uImage 27 05 19 56
fs      2363392    SquashFS hsqs
mtd: loader ext uitron uboot bootargs kernel fs app para NOUSE ptzmcu (/dev/mtd9)
```

## References

- `pakler` 0.2.0 (MIT), <https://pypi.org/project/pakler/> — section/header
  structures, CRC algorithm.
- `reolinkfw` 2.0.0 (AT0myks), <https://github.com/AT0myks/reolink-fw> —
  higher-level parsing, section names.
- Firmware archive with 900+ parsed samples:
  <https://github.com/AT0myks/reolink-fw-archive> (`pak_info.json`).
