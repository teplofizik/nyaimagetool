# NyaFsSonyEricsson

Sony Ericsson A1/A2 firmware containers (`BABE`, `.mbn` / `.fbn`) and the
DB2010/DB2020 `semcfs` filesystem.

- `image.babe` (aliases `babe`, `se-babe`, `se-mbn`, `se-fbn`, `sony-ericsson`) —
  read-only. The BABE header is followed by code/data blocks with load
  addresses; each block is exposed as `blk_<address>`. When the payload carries
  a version-23 (DB2010) or version-26 (DB2020) semcfs header, a dense `semcfs`
  child is rebuilt from the blocks.
- `image.semcfs` (aliases `semcfs`, `se-semcfs`, `se-fs`,
  `sony-ericsson-fs`) — read-only. Normalizes the semcfs FTL and exposes its
  FAT12/FAT16 partitions as `partition1` … `partitionN`. The phone root is
  used as the default filesystem (largest v23 volume, partition #1 for v26).

```text
load K800_R8BF003_FS_..._RED52.fbn
ls /                         # root FAT: TPA, IFS, SYSTEM
ls /TPA                      # SETTINGS, USER, ...
inspect <file>               # platform, version, maps, partitions
load.sub <file> semcfs/partition3
ls /                         # IFS partition
extract <file> blk_45e00000 out.bin

load K750_R1CA021_FS_..._RED49.fbn
ls /                         # TPA, IFS, SYSTEM, SMSDATA
```

The K750/K800 FS images are real FAT12/FAT16 volumes; the semcfs layer is a
software FTL that only relocates blocks. The K800 v26 image matches SEFStool
v4.7 byte-for-byte. The K750 v23 image is flattened from the 0x400 data blocks
and their trailing 4-byte `0xAA00 | block` headers; the FAT volumes are then
searched at 0x200 boundaries because several partitions start at an odd sector.
This exposes 5 partitions (root FAT16 + 4 FAT12) and matches SEFSTool v1.1's
395 extracted files.

See [FORMAT.md](FORMAT.md).

## Samples

- K800/K790 (DB2020, FS v26): `archive.org/details/se-nse-collection-of-sonyericsson-software`
  contains `SEFStool4.exe` v4.7 and `main2raw.exe`; the K800 R8BF003 FS gives
  5 partitions and 422 files.
- K750/W800 (DB2010, FS v23): the 2007 `SEFSTool.exe` v1.1 accepts the `.fbn`
  directly and extracts 395 files. `image.semcfs` reads the v23 volume
  (`TPA`/`IFS`/`SYSTEM`/`SMSDATA`).
- Spec/implementation: `farid1991/seftool` `src/emp/v3/babe.{c,h}`
  (GPL-2.0) for BABE; the semcfs layers were reverse engineered from
  SEFStool v4.7 (v26) and SEFSTool v1.1 (v23).
- Corpus samples: `private/vendor-raw/se-k750-main.mbn`,
  `private/vendor-raw/se-k750-fs.fbn`,
  `private/vendor-raw/se-k800-fs.fbn`. Tests: `BabeTests`, `SemcfsTests`.
