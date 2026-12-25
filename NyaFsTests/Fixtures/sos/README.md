# Apple SOS (Apple III) test fixtures

Both images are real 140 KiB Apple III SOS disks in DOS 3.3 sector order
(`.dsk`), downloaded from apple3.org and stored with deterministic gzip
(mtime 0).

- `sos-10-sysutils.dsk.gz` — Apple 3 SOS 1.0 System Utilities, source:
  `https://apple3.org/Software/system/Apple3SOS1.0SysUtils.dsk`.
  Volume `UTILITY`, 280 blocks, 13 files, volume marker `0x75`,
  `entries_per_block = 12` (SOS 1.0 layout). Files are mostly read-only
  (`access = 0x01`, mode 0444), `SYSTEMP00001` is writable (mode 0644) and has
  a zero timestamp; `QUME.DRIVER`/`AUDIO.DRIVER` have aux type `$0054`.
- `sos-cobol-demo.dsk.gz` — Apple 3 COBOL Demo Disk 5, source:
  `https://apple3.org/Software/programming/cobol/Apple3CobolDemoDisk5.dsk`.
  Volume `DEMO`, 280 blocks, root files `STOCK1.CBL`, `PI.CBL`, `STOCK2.CBL`
  (Pascal text type `$03`) plus subdirectory `COBOL` (storage `0x0D`, key
  block 38, header magic `0x76`, parent entry 5) containing `FORMS2.CH1`,
  `FORMS2.CH2`, `FORMS2.GN1` (seedlings) and `FORMS2.GN2` (sapling), all type
  `$04` text (7 files total).

The tests also derive a ProDOS-ordered `.po` copy in memory using the standard
DOS 3.3 interleave table.
