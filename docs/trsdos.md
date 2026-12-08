# TRS-80 TRSDOS 2.3 family / LS-DOS (external plugin, read/write)

`NyaFsAncientFs` reads and writes the TRSDOS 2.3-family filesystem
(TRSDOS 2.3, TRSDOS 6, LDOS 5 and LS-DOS 6) on TRS-80 Model III/4 DMK
images:

```text
load "CHURCH DATA.dmk"
ls /
export out/

build layout.yaml fresh.dmk
store fresh.dmk ramfs trsdos
```

The DMK container is unpacked into a track/sector map. The directory
cylinder is taken from byte 2 of the boot sector (normally cylinder 20; the
reader falls back to 17): sector 0 holds the granule allocation table (GAT),
sector 1 the hash index table (HIT), and sectors 2-17 the 128 directory
entries of eight 32-byte records each. Data is allocated in granules of six
sectors (three per cylinder).

## Reader support

- 32-byte TRSDOS 2.3-family directory entries, 8.3 names;
- four extents per entry, linked through FXDE continuation entries
  (`90` attribute, previous-entry locator in byte 1, `FE`/locator in bytes
  30-31);
- HIT verification: the HIT byte at an entry's locator is the one-byte hash
  of its padded name;
- exact sizes from the 16-bit sector count (bytes 20-21) and the EOF offset
  (byte 3): a partly filled last sector is counted in the sector count;
- read-only files when the protection level is READ or higher;
- flat namespace; `BOOT.SYS` and `DIR.SYS` are ordinary directory entries.

## Writer

`TrsDosWriter` builds a fresh 40-cylinder LS-DOS 6.3 data disk:

- 40 cylinders x 18 double-density sectors x 256 bytes, wrapped in a DMK
  container with a 16-byte header, `0x1900`-byte tracks, the usual IDAM
  pointer table, `A1` sync bytes and valid IDAM/data CRCs;
- granules of six sectors (three per cylinder), the GAT in sector 0, the
  HIT in sector 1 and 16 directory sectors in cylinder 20;
- the GAT marks the boot granule, the directory cylinder and every allocated
  granule (unused high bits set, as LS-DOS writes them), with the lock-out
  table available;
- each extent stays inside one cylinder; files with more than four extents
  use FXDE continuation entries;
- the 128 directory entries are addressed through the sparse locator space
  `(entry << 5) | (sector - 2)`;
- exact sizes, blank passwords, no dates; the writer maps unreadable
  (read-only) modes to protection level READ;
- limits: 128 directory entries (including `BOOT.SYS` and `DIR.SYS`) and 116
  data granules (178 176 bytes);
- `BOOT.SYS` and `DIR.SYS` are regenerated; the boot sector only records the
  directory cylinder, so the result is a data disk, not a bootable system
  disk.

## Limitations

- TRSDOS 1.3 (48-byte entries, three-sector granules, 1-based sector numbers)
  is not supported;
- single-sided, 18-sector, 256-byte DMK images only;
- NEWDOS/80, DOSPLUS and LDOS directories larger than 16 sectors are not
  supported;
- file dates and passwords are not written;
- boot code is not generated.

## Verification

- real `sample0.dmk` / `sample1.dmk` (`CHURCH DATA`, TRS-80 Model 4
  LS-DOS 6.3 disk): the reader extracts all 17 files byte-for-byte
  identically to `trs80-tool` (`lkesteloot/trs80`, MIT), including
  `CHURCH00.PM1` (2 304 bytes) and `MONEY000.KEY` (410 bytes);
- `TrsDosTests` checks the corrected sizes, `CHURCH00.PM1` SHA-256, the
  pipeline, the writer round-trip, a real-disk rebuild, multi-entry (FXDE)
  files, empty and read-only files and the 128-entry / 116-granule limits;
- disks written by `TrsDosWriter` are accepted by `trs80-tool`: `info`
  reports LS-DOS 6.3, `check` reports no damage, `dir`/`extract` return the
  original files byte-for-byte, and `disk add` can add a file to the written
  image (the reader then sees it);
- `store` of a loaded real LS-DOS disk preserves all 15 visible files
  byte-for-byte.
