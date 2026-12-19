# TP-Link MiniFS

Header (big-endian, 0x1C bytes):

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 16 | `MINIFS` + ten NUL bytes |
| `0x10` | 4 | version (1/2/3) |
| `0x14` | 4 | file count |
| `0x18` | 4 | uncompressed size of the largest file |

## Version 1

`file count` records of 88 bytes follow the header:

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 80 | path, NUL-terminated |
| `0x50` | 4 | compressed blob length |
| `0x54` | 4 | blob offset, relative to the blobs area |

The blobs area starts after the inode table; each blob is an LZMA-alone stream
with the file contents.

## Version 2

| Offset | Size | Field |
| --- | --- | --- |
| `0x1C` | 4 | files-area length |

The files area contains records followed by their data:

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 16 | MD5 of the absolute path |
| `0x10` | 4 | data length |
| `0x14` | 4 | data offset, relative to the files area |
| `0x18` | 4 | uncompressed length |
| `0x1C` | 4 | compression: 0 = LZMA, 2 = raw, 4 = lzma_2014 (compatibility decode, see below) |

## Version 3

| Offset | Size | Field |
| --- | --- | --- |
| `0x1C` | 4 | name-table length |
| `0x20` | n | name table (NUL-terminated strings, padded to 4 bytes) |
| ... | 20 × count | inodes |

Inode:

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 4 | directory-path offset in the name table |
| `0x04` | 4 | file-name offset in the name table |
| `0x08` | 4 | blob index |
| `0x0C` | 4 | file offset in the decompressed blob |
| `0x10` | 4 | file length |

After the inodes come `max(blob index) + 1` blob metadata records:

- 12-byte records: `offset`, `length`, `uncompressed length`;
- 8-byte records: `offset`, `length` (uncompressed size is taken from the LZMA
  header).

The record size is inferred from the first blob: with 8-byte records the first
LZMA header's uncompressed-size field is `0xFFFFFFFFFFFFFFFF`. Blob offsets are
relative to the blobs area (after the metadata). Each blob is an LZMA-alone
stream; files are slices of the decompressed blob.

Names are deduplicated in the name table (directories and file names are stored
separately).

## Notes

- Zero-length files are valid (inode length 0).
- Version 2 has no paths: names are synthesized from the path MD5.
- `lzma_2014` (compression value 4) is a compression type in v2, **not** a
  MiniFS format version; MiniFS format versions 1/2/3 are the only known
  layouts. No public image containing compression 4 has been located yet, and
  the BANG reference parser also rejects it. NyaImageTool accepts a standard
  LZMA-alone stream and falls back to raw LZMA1 (properties `0x5A`/`0x5D`,
  8 MiB dictionary, output size from the v2 record); if neither decodes, the
  image is rejected.
- Read-only; no writer.
