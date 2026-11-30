# TP-Link EN75xx (EcoNet) firmware

Observed on VC220-G3u (GPON), XC220-G3v (XPON) and VX230v (VDSL). All start
with the little-endian magic `03 00 00 03` and a vendor header of roughly
64 KiB; the payloads themselves are not encrypted.

| Part | Content |
| --- | --- |
| `boot` | LZMA-alone stream, small (decompresses to a boot stage) |
| `kernel` | LZMA-alone stream, Linux/MIPS kernel |
| `rootfs` | SquashFS 4.0, LZMA-compressed blocks |

Typical offsets:

| Image | boot | kernel | rootfs |
| --- | --- | --- | --- |
| VC220-G3u V2 | `0x10200` | `0x20400` | `0x17DAEC` |
| XC220-G3v V2 | `0x20200` | `0x40400` | `0x24B11B` |
| VX230v V1 | `0x10200` | `0x20400` | `0x404505` |

The parser does not depend on these offsets: it scans for validated LZMA-alone
headers (properties byte `0x5D`, plausible dictionary and size, zero range-coder
prefix) and for a SquashFS 4.0 superblock (`hsqs`, major 4, block log 12..20,
`bytes_used` within the file).

## Notes

- The vendor header contains hashes/obfuscated data; it is reported only as the
  container magic and is not rebuilt.
- Some images put the first LZMA stream at `0x20200` (a 64 KiB larger header);
  the anchor scan handles both layouts.
- Writing is not supported.
