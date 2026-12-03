# NyaFsSonyEricsson

Sony Ericsson A1/A2 firmware containers (`BABE`, `.mbn` / `.fbn`) and the
DB2020 `semcfs` filesystem.

- `image.babe` (aliases `babe`, `se-babe`, `se-mbn`, `se-fbn`, `sony-ericsson`) —
  read-only. The BABE header is followed by code/data blocks with load
  addresses; each block is exposed as `blk_<address>`. When the payload is a
  version-26 semcfs image, a dense `semcfs` child is rebuilt from the blocks.
- `image.semcfs` (aliases `semcfs`, `se-semcfs`, `se-fs`,
  `sony-ericsson-fs`) — read-only. Normalizes the map-based semcfs image and
  exposes its FAT12/FAT16 partitions (`partition1` … `partitionN`). Partition
  #1 is the phone root and is used as the default filesystem.

```text
load K800_R8BF003_FS_..._RED52.fbn
ls /                         # root FAT: TPA, IFS, SYSTEM
ls /TPA                      # SETTINGS, USER, ...
inspect <file>               # version, maps, partitions
load.sub <file> semcfs/partition3
ls /                         # IFS partition
extract <file> blk_45e00000 out.bin
```

The K750/K800 FS images are real FAT12/FAT16 volumes; the semcfs layer is a
software FTL (map blocks) that only relocates blocks. All non-zero blocks of
SEFStool's normalized image are found byte-for-byte in the raw image, and our
normalized image matches SEFStool v4.7 byte-for-byte for the K800 sample.

See [FORMAT.md](FORMAT.md).

## Samples

- K800/K790 (DB2020, FS v26): `archive.org/details/se-nse-collection-of-sonyericsson-software`
  contains `SEFStool4.exe` v4.7 and `main2raw.exe`; the K800 R8BF003 FS gives
  5 partitions and 422 files.
- K750/W800 (DB2010, FS v23): the 2007 `SEFSTool.exe` v1.1 accepts the `.fbn`
  directly and extracts 395 files; FS v23 uses a different header layout and is
  not yet handled by `image.semcfs`.
- Spec/implementation: `farid1991/seftool` `src/emp/v3/babe.{c,h}`
  (GPL-2.0) for BABE; the semcfs map layer was reverse engineered from
  SEFStool v4.7.
- Corpus samples: `private/vendor-raw/se-k750-main.mbn`,
  `private/vendor-raw/se-k750-fs.fbn`,
  `private/vendor-raw/se-k800-fs.fbn`. Tests: `BabeTests`, `SemcfsTests`.
