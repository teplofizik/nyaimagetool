# Apple Pascal test fixture

`pascal-sample.dsk.gz` is a real 140 KiB Apple Pascal (UCSD p-System) volume,
decompressed from `A2PascalExamples.zip/PASCAL08.DSK` from the Apple II archive
collection at `ftp.apple.asimov.net/images/programming/pascal/` (also included in
the sample set of `hughbe/ApplePascalVolumeReader`).

- Volume name `PSCAL08`, 280 blocks of 512 bytes, 23 files:
  15 `.TEXT` files (Pascal TEXT format, 1024-byte header pages) and
  8 `.CODE` files.
- Stored in DOS 3.3 sector order (a plain `.dsk`); blocks 2-5 hold the directory.
- Includes files with partial last blocks: `CLOCK.ALL.TEXT` (20176 bytes,
  last block 208 bytes) and `LCART1.1.TEXT` (3866 bytes, last block 282 bytes).
- Dates include `CLOCK.ALL.TEXT` 1980-07-26 and `LCART1.1.TEXT` 1981-02-02.

The `.gz` was produced with deterministic gzip (mtime 0). The reader also accepts
the ProDOS block-ordered form (`.po`), which the tests derive in memory.
