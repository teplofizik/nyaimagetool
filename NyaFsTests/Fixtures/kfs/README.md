# Plan 9 kfs fixtures

`kfs-sample.img.gz` is an independently generated Plan 9 kfs volume
(1024 blocks × 1024 bytes, 1 MiB uncompressed, 716 free blocks) built by
`F:\NYAFS\temp\plan9\kfs_tool.py` from the Plan 9 C source structures
(`superream`/`addfree`, `Dentry`, `Tag`, indirect blocks):

- root `uid`/`gid` = -1 (`0xFFFF`), mode 0777; qid 1;
- `/README.TXT` (26 bytes), `/EMPTY.DAT` (0 bytes), `/DEEP/RO.DAT` (mode 0444),
  `/DEEP/SUB/NOTE.TXT`;
- `/BIG.BIN` (300000 bytes, pattern `(i*37+11)&0xff`) using direct + single
  indirect + double indirect blocks (`INDPERBUF=254`, `Tind1`/`Tind2`);
- free-list cache in the superblock with two `Tfree` continuation blocks.

SHA-256 of `/BIG.BIN`:
`393c3c6065791b3928f83d09038cc8972d16a4acfeb5774e4a704805b245d71a`.

Used by `NyaFsTests/KfsTests.cs`; see `docs/kfs.md`.
