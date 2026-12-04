# NyaFsSonyEricsson

Sony Ericsson A1/A2 firmware containers (`BABE`, `.mbn` / `.fbn`) and the
DB2010/DB2020/DB3150 `semcfs` filesystem.

- `image.babe` (aliases `babe`, `se-babe`, `se-mbn`, `se-fbn`, `sony-ericsson`) —
  read-only. The BABE header is followed by code/data blocks with load
  addresses; each block is exposed as `blk_<address>`. When the payload carries
  a version-23 (DB2010), version-26 (DB2020) or DB3150 semcfs image, a dense
  `semcfs` child is rebuilt from the blocks.
- `image.semcfs` (aliases `semcfs`, `se-semcfs`, `se-fs`,
  `sony-ericsson-fs`) — read-only. Normalizes the semcfs FTL and exposes its
  FAT12/FAT16 partitions as `partition1` … `partitionN`. The phone root is
  used as the default filesystem (largest v23/DB3150 volume, partition #1 for
  v26).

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

load K850_R1FA035_FS_..._RED52.fbn
ls /                         # TPA, SYS, BOOT, IFS, SYSTEM
```

The K750/K800/K850 FS images are real FAT12/FAT16 volumes; the semcfs layer is
a software FTL that only relocates blocks. The K800 v26 image matches SEFStool
v4.7 byte-for-byte. The K750 v23 image is flattened from the 0x400 data blocks
and their trailing 4-byte `0xAA00 | block` headers; the FAT volumes are then
searched at 0x200 boundaries because several partitions start at an odd sector.
This exposes 5 partitions (root FAT16 + 4 FAT12) and matches SEFSTool v1.1's
395 extracted files.

K850 (DB3150) uses a 0x2880-byte BABE header and a map table stored after the
data blocks. Its values are 0-based, so the same map code is reused with a
different interpretation. The root FAT16 (`PHONE`, 70 488 576 bytes at
`0xE00`) gives 732 files / 357 directories; four more FAT volumes follow.

See [FORMAT.md](FORMAT.md).

## Samples

- K800/K790 (DB2020, FS v26): `archive.org/details/se-nse-collection-of-sonyericsson-software`
  contains `SEFStool4.exe` v4.7 and `main2raw.exe`; the K800 R8BF003 FS gives
  5 partitions and 422 files.
- K750/W800 (DB2010, FS v23): the 2007 `SEFSTool.exe` v1.1 accepts the `.fbn`
  directly and extracts 395 files. `image.semcfs` reads the v23 volume
  (`TPA`/`IFS`/`SYSTEM`/`SMSDATA`).
- K850 (DB3150/A2): `se.tom.ru/firmwares/m/k850/` (R1FA035 C-ASIA RED52, FS
  only). `image.semcfs` reads the 0-based map layer and the `PHONE` FAT16 root.
- Spec/implementation: `farid1991/seftool` `src/emp/v3/babe.{c,h}`
  (GPL-2.0) for BABE; the semcfs layers were reverse engineered from
  SEFStool v4.7 (v26), SEFSTool v1.1 (v23) and the K850 sample (DB3150).
- Corpus samples: `private/vendor-raw/se-k750-main.mbn`,
  `private/vendor-raw/se-k750-fs.fbn`,
  `private/vendor-raw/se-k800-fs.fbn`,
  `private/vendor-raw/se-k850-fs.fbn`. Tests: `BabeTests`, `SemcfsTests`.
