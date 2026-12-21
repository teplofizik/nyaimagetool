# AMSDOS / CPC DSK fixtures

Both images are real Amstrad CPC disks from the `test_disks` directory of
[CPC-DISK](https://github.com/ChristopheCruz/CPC-DISK) (MIT License,
Copyright (c) 2026 Christophe Cruz). They are gzip-compressed here:

| File | Uncompressed size | SHA-256 (uncompressed) | Contents |
|---|---|---|---|
| `robot.dsk.gz` | 194,816 B | `af85cac1da752fb5af471b6bc8035632cbd2a487f4abd225d124661b828b1a98` | Real DATA-format disk, TCP `CPDRead v3.24`, 40T x 1S x 9S x 512B, 10 files (raw text/source files up to 45,312 B and AMSDOS-header BASIC/binary files, some using multiple 16 KiB extents) |
| `cpm22.dsk.gz` | 194,816 B | `07c2ed91fb9dd38bcf4153f3464250c8e37636b46d741be59b9f79b278ce8053` | Real SYSTEM/CP/M 2.2 disk, `CPCDiskXP v2.5`, 2 reserved tracks, 24 files (CP/M `.COM` tools, header files `RITDEMO.BIN`, `ROINTIME.DEM`, protected BASIC `DISC.BAS`) |

The files are used by `NyaFsTests/AmsdosTests.cs` to verify DSK/Extended DSK
reading, sector-ID lookup with interleaved sectors, CP/M directory extents,
AMSDOS headers and DATA/SYSTEM layouts. See `docs/amsdos.md` for format
details and verification results.
