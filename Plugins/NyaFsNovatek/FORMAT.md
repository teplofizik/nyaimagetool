# Novatek BCL1 firmware

All multi-byte header fields are big-endian.

## Header (0x10)

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 4 | magic `BCL1` |
| `0x04` | 2 | checksum (vendor) |
| `0x06` | 2 | algorithm id (e.g. 9) |
| `0x08` | 4 | uncompressed size |
| `0x0C` | 4 | compressed size |
| `0x10` | — | compressed payload |

## Mona LZ payload

The first payload byte is the escape byte. The stream is then processed as:

- normal byte → literal;
- escape byte followed by a non-zero byte → match:
  - variable-length `match_length` (7 bits per byte, MSB = continuation,
    value `(value << 7) | (byte & 0x7F)`);
  - variable-length `match_distance`;
  - copy `match_length` bytes from `dst - match_distance` (overlapping copies
    repeat; before the output start a zero is emitted);
- escape byte followed by `0x00` → literal escape byte.

The output is truncated/padded to the declared uncompressed size (the parser
exposes the actual decoded length).

## Notes

- BCL1 is used by older Novatek-based SJ4000 units; Allwinner V3 units use
  IMAGEWTY + eGON instead.
- The checksum/algorithm fields are reported but not verified.
- Decompressed payloads contain JPEG/AVI assets (SOI/EOI, RIFF/AVI); they are
  preserved as opaque bytes in `firmware.bin`.
