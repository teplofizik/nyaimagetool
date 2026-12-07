# MicroDOS fixtures

- `bk-mkdos-chekit.img` — real 819,200-byte MicroDOS-family (MKDOS) disk from
  the `3cky/bkemu-android` test resources (`test disk.img`, "CHEKIT+" boot
  sector). It has 8 root directories, 86 files, a nested `PROG/RYNOK`
  directory and KOI8-R names (`ALMIC/ЗАРПЛАТА`).
- `norton-102.bkd` — real 727,552-byte NORTON v1.02 disk. The catalog count is
  `0xFFFF` (full catalog), with 62 live records (34 unique names), protected
  files and deleted entries.

The same images are in the corpus as `public/ancient/bk-mkdos-chekit.img` and
`public/ancient/bk-norton-102.bkd`.
