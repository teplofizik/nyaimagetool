# INSTAR BNEG

Old container used by uClinux-based INSTAR cameras (IN-2905 v2 and the 2010s
"HD" series). Everything is little-endian.

## Header (20 bytes)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x00 | char[4] | magic `BNEG` |
| 0x04 | u32 | major (1) |
| 0x08 | u32 | minor (1) |
| 0x0C | u32 | kernel length |
| 0x10 | u32 | rootfs length |

`kernel` starts at 0x14, `rootfs` right after it. In the IN-2905 v2 sample the
sum `20 + kernel + rootfs` equals the file size exactly.

## Sample (`Firmware_57_35_2_59.bin`, IN-2905 v2, 1 726 404 bytes)

```
BNEG 1.1  kernel 740 272  rootfs 986 112   (sum = 1 726 404)
kernel: ZIP 50 4b 03 04, single entry "linux.bin" 1 547 720 B (deflated 740 120)
        linux.bin is a bFLT uClinux executable
rootfs: -rom1fs- (big-endian Linux ROMFS, 986 112 B)
```

## References

- Spec: `armijnhemel/binaryanalysis-ng`
  `src/bang/parsers/firmware/instar_bneg/instar_bneg.ksy` (MIT).
- Independent handler: `onekey-sec/unblob`
  `unblob/handlers/archive/instar/bneg.py`.
- Downloads: `https://wiki.instar.com/en/Downloads/Outdoor_Cameras/IN-2905_V2/`
  (direct files under `https://wiki.instar.com/dl/IN-2905/`).
- The newer cameras ship an `update.pkg` (ZIP-like archive with
  `PK\x03\x07` local headers) — a different format, not handled here.

## `update.pkg` (newer cameras)

A ZIP archive with permuted structure signatures and a trailer:

| Structure | Standard | INSTAR |
|-----------|----------|--------|
| local header | `PK\x03\x04` | `PK\x03\x07` |
| central directory | `PK\x01\x02` | `PK\x01\x08` |
| EOCD | `PK\x05\x06` | `PK\x05\x09` |

After the EOCD there is a 128-byte vendor trailer (`00 00 40 00 00 00`, ASCII,
zeros, then a 32-char hex digest), so the EOCD is not at the end of the file.

Entries are ordinary ZIP records (stored or deflated) with `UT`/`ux` extra
fields; the tree looks like `mnt/mtd/ipc/...`, `bin/...`, `etc/...`.

Sample: `IN-8015_FW_4.1.2.48_WebUI_3.3.(378)_update.zip` (9.1 MB) contains
`update.pkg` (9 233 093 B, 368 entries, EOCD at 0x8CE22F, trailer 128 B).

Handling: walk the local headers by their own sizes, walk the central directory
from the EOCD, patch the three signatures in a copy, truncate at `EOCD + 22` and
feed the result to the standard ZIP reader (`archive.instar-pkg`).
