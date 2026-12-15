# TP-Link VxWorks firmware + MemFS

Reference: TL-WR543G v2 (`wr543gv2-en-up.bin`, 1 048 196 bytes), as described in
Quarkslab's "Reverse Engineering a VxWorks OS Based Router".

## Outer container

| Offset | Content |
| --- | --- |
| `0x00` | big-endian size field (file size - 20) |
| `0x04` | vendor header/checksums and a table |
| `0x54B5` | zlib stream (deflate) |

The zlib stream decompresses to a 2 668 912-byte MIPS big-endian VxWorks
application. The parser does not hardcode `0x54B5`: it scans the first 256 KiB
of the header for a valid zlib header, decompresses it (128 MiB cap) and checks
that the result contains a valid MemFS.

Detected on the reference image: header `0x54B5`, zlib at `0x54B5`, application
2 668 912 bytes, MemFS at `0x1DD1C0` with 16 files.

## MemFS ("OWFS")

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 32 | `OW` repeated 16 times (ASCII `OWOW...`) |
| `0x20` | 4 | version (big-endian, 1) |
| `0x24` | 4 | file count (big-endian) |
| `0x28` | `0x4C * count` | file entries |

Entry (`0x4C` bytes):

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | `0x40` | NUL-terminated path (`/rc_filesys/...`) |
| `0x40` | 4 | file size (BE) |
| `0x44` | 4 | file offset (BE), relative to the MemFS header |
| `0x48` | 4 | reserved (0) |

Some devices put an extra flag DWORD before the entries (`version`, `count`,
`flags`, then entries); the parser accepts both layouts and validates names and
file ranges.

## Linksys VxWorks image (WRT54G/GS v5-v6)

Reference: Jeremy Collake's `wrt_vx_imgtool` (`imghdr.h`). Header is 0x200 bytes,
`nCodePattern` at `0x00` (e.g. `5VGW` = WGV5 reversed), image format `U2ND` at
`0x0E`, header size at `0x106` (BE, 0x200), checksum at `0x108` (BE), model at
`0x140`, vendor at `0x160`, trailing descriptors at `0x180`, primary
descriptors at `0x1C0` (8 × `{u32 id, u32 size}`). File data follows the header
in descriptor order; trailing files follow primaries.

Checksum: sum of big-endian u32 words over the whole image with the checksum
field zeroed, then `~(sum - 1)`.

Known file ids: 1 `bootrom.bin`, 2 `vxworks.bin`, 3 `igwhtm.dat`,
6 `langpak_en.dat`. Real sample: `vxworks_killer_g_v06.bin` (WRT54G, one
`bootrom.bin` of 326 656 bytes, checksum valid).

## Writing

`store out.bin all linksys-vxworks` rebuilds the image from the loaded plan:

- the original 0x200 header is preserved (code pattern, model, vendor, date,
  versions and unknown bytes);
- primary and trailing descriptors are rewritten in packing order; dropped
  children (`drop bootrom.bin`) are omitted;
- file data is re-packed after the header and the whole image is aligned to 4
  bytes;
- the checksum at `0x108` is recalculated (`~(sum(BE u32) - 1)` with the field
  zeroed), so `inspect` reports `checksum-ok=yes`.

An unchanged image is returned byte-for-byte. `import` can replace a file from
another Linksys image before storing.


- The firmware header is not decoded: the size field and zlib/MemFS validation
  are enough to identify the format.
- Other files (HTML pages, images) may also be embedded directly in the MIPS
  application outside MemFS; only the MemFS container is exposed as a filesystem.
- Writing is not supported.
