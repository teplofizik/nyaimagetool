# TP-Link v1/v2/v3 firmware header

All header fields are big-endian unless noted otherwise. The header is 0x200
bytes.

## Version field

The version is stored so that the first four bytes read `01 00 00 00`,
`02 00 00 00` or `03 00 00 00` (little-endian value 1/2/3).

## v1 header

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 4 | version (1) |
| `0x04` | 24 | vendor name, NUL-padded |
| `0x1C` | 36 | firmware version, NUL-padded |
| `0x40` | 4 | hardware id |
| `0x44` | 4 | hardware revision |
| `0x48` | 4 | region code |
| `0x4C` | 16 | MD5 (salted) |
| `0x5C` | 4 | unknown (0) |
| `0x60` | 16 | MD5 #2 |
| `0x70` | 4 | unknown (0xFFFFFFFF) |
| `0x74` | 4 | kernel load address |
| `0x78` | 4 | kernel entry point |
| `0x7C` | 4 | firmware length |
| `0x80` | 4 | kernel offset |
| `0x84` | 4 | kernel length |
| `0x88` | 4 | rootfs offset |
| `0x8C` | 4 | rootfs length |
| `0x90` | 4 | bootloader flash offset |
| `0x94` | 4 | bootloader length |
| `0x98` | 6 | version hi/mid/lo (u16 each) |
| `0x9E` | 130 | padding |
| `0x120` | 32 | region string #1 (`00000000;45550000;`) |
| `0x140` | 32 | region string #2 |
| `0x160` | 160 | padding |

If the bootloader length is non-zero and the kernel starts after it, the
bootloader is exposed at `0x200`.

## v2 header

| Offset | Size | Field |
| --- | --- | --- |
| `0x00` | 4 | version (2) |
| `0x04` | 48 | firmware version (`ver. ...`) |
| `0x34` | 4 | hardware id |
| `0x38` | 4 | hardware revision |
| `0x3C` | 4 | additional hardware version |
| `0x40` | 16 | MD5 (salted) |
| `0x50` | 4 | unknown (0) |
| `0x54` | 16 | MD5 #2 |
| `0x64` | 4 | unknown (0xFFFFFFFF) |
| `0x68` | 4 | kernel load address |
| `0x6C` | 4 | kernel entry point |
| `0x70` | 4 | firmware length |
| `0x74` | 4 | kernel offset |
| `0x78` | 4 | kernel length |
| `0x7C` | 4 | rootfs offset |
| `0x80` | 4 | rootfs length |
| `0x84` | 4 | bootloader flash offset |
| `0x88` | 4 | bootloader length |
| `0x8C` | 2 | 0x55AA |
| `0x8E` | 2 | secondary version |
| `0x90` | 1 | 0xA5 |
| `0x91` | 3 | version hi/mid/lo |
| `0x94` | 364 | padding |

The bundled bootloader (if any) starts at `0x200` and the kernel offset already
accounts for its 64 KiB alignment.

## v3 header

Same field layout as v2, version 3, but the image contains:

```
0x00000  first header (0x200)
0x00200  bootloader (up to 0x20000, 0xFF padded)
0x20200  second header (0x200, same layout)
0x20400  kernel + rootfs
```

The second header's `kernel_ofs`/`rootfs_ofs` are relative to the second header
(kernel is normally `0x200` → `0x20400`); absolute offsets are tolerated.
`fw_length` includes the header it belongs to. The v3 RSA signature is stored
reversed in `sig1` at `0xD0`; it is reported as raw bytes only and not verified.

## Notes

- Kernel payloads are usually raw LZMA, gzip or a uImage; the pipeline detects
  the compressed forms it knows.
- Some vendor builds (e.g. Padavan) set the version field to 3 but keep the v2
  single-header layout: if the second header at `0x20200` is invalid, the image
  is parsed with the v1/v2 offsets instead.
- Some builds keep a stale `rootfs_ofs` (flash layout) while the SquashFS is
  stored right after the kernel (TL-WR740N). When the declared offset does not
  hold a filesystem, the parser scans for a SquashFS 4 superblock from the end
  of the kernel and uses its `bytes_used` as the partition size.
- `fw_length` may be zero or larger than the file (padded to the flash
  partition); it is only sanity-checked against the kernel offset.
- Images are padded with `0xFF` to the flash partition size.
- Writing is not supported (the vendor MD5/signature would have to be rebuilt).
