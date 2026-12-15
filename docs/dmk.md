# TRS-80 DMK / CP/M (external plugin, read/write)

`NyaFsAncientFs` reads and writes TRS-80 DMK images whose payload is a CP/M
2.2 filesystem. TRSDOS/LDOS payloads are handled by the [trsdos.md](trsdos.md)
reader/writer.

```text
load "CPM QC.dmk"
ls /
export out/
```

DMK is a low-level track/sector container, not a filesystem. This plugin
extracts the track image and then parses the CP/M directory through the
existing `CpmReader`.

## Reader support

- standard TRS-80 Model 4 CP/M layout: 40 tracks, 18 sectors of 256 bytes;
- two reserved boot tracks, 2 KiB CP/M blocks, 128 directory entries;
- CP/M sector skew 2 (physical order 1, 3, 5, ..., 17, 2, 4, ..., 18);
- DMK IDAM/data-mark parsing with 128/256/512/1024-byte sectors;
- CP/M 8.3 names, user areas, extents and exact record lengths.

## Limitations

- CP/M geometry is fixed to the 40-track/18-sector/256-byte Model 4 format;
- DMK files with missing sectors in any track are rejected;
- TRSDOS/LDOS payloads use the separate `trsdos` format.

## Writer

`DmkCpmWriter` builds a fresh TRS-80 Model 4 DMK:

- fixed geometry: 40 tracks x 18 sectors x 256 bytes, two reserved boot
  tracks, 2 KiB CP/M blocks, 128 directory entries, TRS-80 skew
  `0,2,4,...,16,1,3,...,17`;
- the CP/M layer is built first (directory blocks 0-1, data from block 2) and
  then wrapped into a DMK container: 16-byte header, `0x1900`-byte tracks,
  IDAM pointer table, 0xFE IDAMs, 0xFB data marks;
- directory entries cover up to two CP/M logical extents (32 KiB with 2 KiB
  blocks): the entry's extent number is the **last** extent in the pair, RC is
  the record count in that extent, and the 16 block pointers are split 8+8
  between the two extents;
- top-level `u00`..`u31` directories map to CP/M user areas; nested
  directories are not supported;
- read-only files set the high bit of the extension; empty files are allowed;
- CP/M stores sizes in 128-byte records, so the reader exposes files padded to
  a 128-byte boundary (a fresh 100-byte file reads back as 128 bytes);
- limits: 128 directory entries and 83 data blocks; no boot code is generated
  (the disk is readable, not bootable).

## Usage

```text
load "CPM QC.dmk"
ls /
export out/

build layout.yaml fresh.dmk
store fresh.dmk ramfs dmk-cpm
```

A layout for a fresh disk (the writer always emits 256 016 bytes):

```yaml
schema: 1
format: dmk-cpm
size: 256016
content: { dir: inputs }
```

## Verification

- real `CPM QC.dmk` (TRS-80 Model 4, CP/M 2.2) from the Disk-Archive;
- the extracted sector image matches `cpmtools` with the `trsg` definition
  (`seclen 256`, `sectrk 18`, `blocksize 2048`, `maxdir 128`, `skew 2`,
  `boottrk 2`);
- `DmkCpmTests` checks names, sizes and SHA-256 hashes for `GETMOR.OVL`,
  `MENU.OVL` and `QC.COM`, plus pipeline loading;
- written DMK images are extracted to a raw sector image and read by
  `cpmtools` (`cpmls`/`cpmcp -f trsg`): all 20 real files are listed and
  extracted byte-for-byte, and `cpmcp` can add a new file to the written
  filesystem;
- the writer handles multi-extent files, empty files, user areas and
  read-only flags; 128 directory entries and 83 data blocks are the limits
  (129/84 are rejected).
