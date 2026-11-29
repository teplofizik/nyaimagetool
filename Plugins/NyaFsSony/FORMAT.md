# Sony camera firmware: DAT/FDAT and TPZL

References: `ma1co/fwtool.py` (MIT), `RafalB82/sony-a6000-re`,
`nicolvus/a6000-fw-decomp`. All integers little-endian unless noted.

## DAT container

```
0x00  8   magic 89 55 46 55 0D 0A 1A 0A
0x08  ... chunks:
          u32 BE size
          char[4] type: DATV | PROV | UDID | FDAT | DEND
          payload[size]
```

- `DATV`: u16 BE dataVersion (`0x0100`), u16 BE isLens.
- `PROV`: u16 BE protocolVersion (`0x0100`), 2 reserved.
- `UDID`: u32 BE descriptorCount, then 8-byte descriptors
  (u16 pid, u16 vid, u8 mode; 1 = normal, 2 = updater).
- `FDAT`: encrypted FDAT payload.
- `DEND`: u32 BE CRC32 over everything before the DEND chunk header.

## FDAT (CXD90014)

The encrypted payload is a sequence of 1024-byte blocks:

1. AES-ECB decrypt with `key_aes`.
2. AES-ECB decrypt the result with `key_cxd90014`.
3. First block only: keep bytes 0..511 from step 1, bytes 512..1023 from step 2.
4. Block layout: u16 LE checksum, u16 LE (size | 0x8000 for the last block),
   data, `0xFF` padding. Checksum = sum of u16 LE over bytes 2..1023.

Decrypted FDAT header (0x200 bytes):

| Offset | Field |
| --- | --- |
| `0x00` | `UDTRFIRM` |
| `0x08` | u32 LE header CRC32 (over `0x0C..0x1FF`) |
| `0x0C` | `0100` |
| `0x10` | mode `U` |
| `0x14` | LUW flag `N` |
| `0x20` | version minor (hex) |
| `0x21` | version major |
| `0x24` | u32 model |
| `0x28` | u32 region |
| `0x30` | u32 firmware offset |
| `0x34` | u32 firmware size |
| `0x38` | u32 file system count |
| `0x40` | 28 × 16-byte file systems: mode (U/P), offset, size |

`firmware.tar` and the first `U` file system (`updater.img`, cramfs) are
exposed.

## TPZL

```
0x00  4   "TPZL"
0x04  u32 blockLog2 (12..20, normally 16 = 64 KiB)
0x08  u32 tocOffset (normally 0x18)
0x0C  u32 tocSize
0x18  TOC: N × (u32 offset, u32 size)
data  N blocks, each offset aligned to 512
```

Block decoding:

- `0F 00 <u16 LE size> <data>`: stored record.
- `F0`: LZ77 stream. Flags byte, bit set = match, clear = literal.
  - `flags == 0`: eight literals.
  - match: two bytes `b0 b1`, length = `[3..16,32,64][b0 >> 4]`,
    distance = `((b0 & 0x0F) << 8) | b1`; distance 0 terminates the segment.
  - matches may overlap (copy byte by byte).
- Each block normally decodes to 16 records × 4096 = `1 << blockLog2` bytes.

The decompressed block stream is the partition image (cramfs for `nflasha15`,
raw for the others). The plugin exposes it as `partition.bin`.
