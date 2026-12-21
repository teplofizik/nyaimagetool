# Plan 9 Fossil fixtures

`fossil-sample.img.gz` is an independently generated Plan 9 Fossil volume
(400 blocks × 4096 bytes = 1,638,400 bytes uncompressed; disk header at
128 KiB, superblock block 34, label area from block 35, data area blocks
37..399; 363 data blocks, 233 allocated, 130 free). It is produced by
`F:\NYAFS\temp\plan9\fossil_tool.py` from the Plan 9 Fossil source layout
(`flfmt.c`, `pack.c`, `vac.c`, `source.c`, `file.c`, `check.c`):

- root wrapper: holder block (`RootTag`, type `BtDir`) -> wrapper stream
  entry -> block with `root.source`, `root.msource` and root metadata
  stream entries; root DirEntry has `elem="root"`, qid 1, uid/gid `adm`,
  mode `ModeDir|0755`;
- files: `/BIG.BIN` (900000 bytes, pattern `(i*13+7)&0xff`, depth-2 score
  pointer tree), `/README.TXT` (29 bytes), `/EMPTY.DAT` (0 bytes),
  `/DEEP/NOTE.TXT` (19 bytes), `/DEEP/RO.DAT` (17 bytes, mode 0444);
  directories `/DEEP` (0755) and `/DEEP/SUB` (0750, empty);
- numeric owner strings `100`, `200`, `500`, `600`, `10`, `20` and qids
  2..8 (next qid 9), volume label `FOSSIL_TEST`;
- MetaBlock version-9 DirEntry records sorted by UTF-8 element bytes.

SHA-256 of `/BIG.BIN`:
`616a3d6dca5131f335884ec371291a5b224a5b82611c8ebe7830de7f8e7dabdb`.

Used by `NyaFsTests/FossilTests.cs`; see `docs/fossil.md`.
