# Acorn ADFS / FileCore (`fs.adfs`)

This document covers the old-map / "Hugo" format. The RISC OS 4+ new-map
(E+/big map with long filenames and big directories) is a separate plugin,
see [adfs-newmap.md](adfs-newmap.md).

Acorn ADFS (FileCore, old-map / "Hugo" format) is the hierarchical filesystem
used by BBC Master 128 (ADFS), Acorn Archimedes and RISC OS machines.

- Plugin: `fs.adfs` (aliases `acorn-adfs`, `filecore`, `riscos`, `bbc-adfs`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/AcornAdfsReader.cs`, `AcornAdfsWriter.cs`,
  `AcornAdfsFilesystemPlugin.cs`.
- Extensions: `adf` (single-sided ADFS-S/M), `adl` (double-sided
  track-interleaved ADFS-L).
- Sizes: S = 640 sectors (160 KiB / 40-track single-sided), M = 1280 sectors
  (320 KiB / 80-track single-sided, default), L = 2560 sectors (640 KiB /
  80-track double-sided ADL).

## Format

256-byte sectors, 16 sectors per track.

- Sectors 0 and 1 hold the free space map:
  - sector 0: free-block start sectors as 24-bit LE values at `i*3`,
    total sector count as 24-bit LE at `0xFC`, checksum at `0xFF`;
  - sector 1: free-block lengths at `i*3`, disc id u16 LE at `0xFB`, boot
    option bits at `0xFD`, end-of-list byte count at `0xFE`, checksum at
    `0xFF`;
  - checksum: start with 255, add bytes 254 down to 0 (with the ADFS carry
    adjustment `if total > 255: total = (total + 1) & 0xFF`).
- Sector 2 starts the root directory `$`; every directory occupies 5 contiguous
  sectors (0x500 bytes):
  - header: sequence byte @0, `"Hugo"` @1..4;
  - up to 47 entries of 26 bytes starting @5:
    - name 10 bytes, bit 7 of each byte holds access bit `i`
      (name chars are 7-bit ASCII 0x21..0x7E padded with 0x0D);
    - load address u32 LE @0x0A, exec address u32 LE @0x0E,
      length u32 LE @0x12, start sector u24 LE @0x16, sequence @0x19;
  - end marker zero @0x4CB;
  - footer: directory name (10 B) @0x4CC, parent sector u24 LE @0x4D6,
    title (19 B) @0x4D9, sequence @0x4FA, `"Hugo"` @0x4FB.
- Access bits: 0x01 owner R, 0x02 owner W, 0x04 L (locked), 0x08 D (directory),
  0x10 owner E, 0x20 public R, 0x40 public W, 0x80 public E.
- Entries are sorted case-insensitively by name. Files are contiguous sector
  chains; directories have entry length 0x500 and start sector pointing to
  their 5-sector block.
- ADL (ADFS-L) interleaves the two sides per track: logical sectors 0..1279
  map to side 0 (`track*32 + sec`), logical sectors 1280..2559 to side 1
  (`track*32 + 16 + sec`).

The root `$` directory maps directly to the NyaFS root `/`; subdirectories are
normal nested directories. Files get POSIX-style permissions from the access
bits (locked/read-only clears write); directories are 0755. Load/exec addresses
and the exact access byte are exposed as xattrs and preserved on write:

- `adfs.load` — 4-byte little-endian load address;
- `adfs.exec` — 4-byte little-endian execution address;
- `adfs.access` — 1-byte on-disc access byte.

## Writer

Options (`set ramfs adfs.<name> <value>`):

- `adfs.title` — root directory title (up to 19 ASCII chars, default `NYAFS`);
- `adfs.format` — `s` (160K), `m` (320K, default), `l` (640K ADL). If
  `FsSize` is set, it must be exactly 163 840, 327 680 or 655 360 bytes and
  overrides `format`.

The writer builds a fresh old-map ADFS image: root directory at sectors 2..6,
subdirectories and files allocated contiguously from sector 7, one free-space
map block at the end, sorted directory entries (47 max per directory, names up
to 10 printable ASCII characters), load/exec/access from `adfs.*` xattrs when
present (otherwise derived from the POSIX mode). Symlinks are written as files
containing their target text (like DFS). Only files and directories are
supported.

## Verification

- Real fixture `NyaFsTests/Fixtures/adfs/adfs-test.adf` (320 KiB, 1280
  sectors) generated with the independent Python `beebtools.adfs` library:
  title `TESTDISC`, disc id `0x1234`, nested `GAMES/SAVES`, files with custom
  load/exec/access, locked/read-only and public-exec files, empty file and
  10-character name. `AcornAdfsTests` reads it, imports it through
  `BaseFsReader`, and checks all modes/xattrs/content.
- Writer round-trips S/M/L formats (including ADL interleaving) and invalid
  input rejection — `AcornAdfsTests` 6/6.
- Independent oracle: `beebtools` reads our generated 320 KiB ADF and 640 KiB
  ADL images with the same 9 entries, load/exec/access metadata, titles and free
  space; adding a file to our ADL image with `beebtools` succeeds and its reader
  sees the new entry.

Reference: `beebtools.adfs` (`createAdfsImage`, `ADFSImage`, `ADFSSide`),
<https://github.com/tom-seddon/beebtools> (MIT).
