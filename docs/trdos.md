# TR-DOS (ZX Spectrum)

TR-DOS is the disk operating system used by the ZX Spectrum +3 and by
Beta Disk Interface clones. A `.trd` file is a raw byte dump of the disk
surface: 256-byte sectors, 16 sectors per track.

- Plugin: `fs.trdos` (aliases `tr-dos`, `trd`, `zx-spectrum`, `zx`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/TrDos{Reader,Writer,FilesystemPlugin}.cs`.
- Reference: <https://github.com/moroz1999/zx-files>
  (`docs/formats/trd.md`, `src/ZxSpectrum/TrDos`).

## Layout

```text
0x0000  catalogue: 128 entries x 16 bytes
0x0800  disk information sector (256 bytes)
0x0900  file data (addressed by track/sector)
```

Catalogue entry:

```text
0   name[8]        space padded; first byte 0x01 = deleted, 0x00 = end
8   extension      B/C/D/# (other extensions are legal)
9   u16            first parameter (start address / program length)
11  u16            second parameter (length / array length)
13  u8             length in sectors
14  u8             start sector
15  u8             start track
```

File data starts at `(track * 16 + sector) * 256`. The disk-information
sector stores the first free sector/track, disk type (`22` = 80 tracks /
2 sides, `23` = 40/2, `24` = 80/1, `25` = 40/1), file count, free sectors and
the 8-byte label. Byte `+231` carries the TR-DOS marker `0x10`.

Length handling follows the reference parser:

- `B` (BASIC): `programWithVariablesLength`; trusted only if it occupies the
  declared sector count, otherwise the whole allocation is exposed.
- `C` (code) and unknown extensions: declared length with the same sector
  check.
- `D` (data array): declared array length.
- `#` (print): declared length, at least 4096 bytes.

Deleted entries (first byte `0x01`) are skipped. The reader is flat; TR-DOS
has no directories or permissions.

## Writer

`TrDosWriter` builds a fresh image:

- `set ramfs trdos.type 22|23|24|25` — disk type; without it the type is
  inferred from the filesystem size (`655360` -> 22, `327680` -> 23,
  `163840` -> 25), so set it explicitly for a 327680-byte single-sided (24)
  image;
- `set ramfs trdos.label "MYDISK"` — 8-character label (default `NYAFS`);
- `set ramfs trdos.ext B` — extension used for names without one (default
  `B`);
- `set ramfs trdos.address 32768` — start address recorded for `C` and unknown
  extensions.

The writer reserves track 0 for the catalogue and information sector and
allocates every file contiguously from track 1/sector 0.  Catalogue entries
are 8-character names (space padded) plus a one-character extension; `.B`
stores the file length in both parameters, `.C` stores the start address and
length, `.D`/`#` store `0` and the length.  The information sector gets the
first free track/sector, the file count, `free = total - 16 - allocated`
sectors, the `0x10` marker and the label.  Limits: 128 files, 255 sectors
(65 280 bytes) per file; zero-length files are written with no allocation.
`#` files are allocated at least 16 sectors (a 4096-byte print buffer), as on
real disks.

Names without a dot receive `trdos.ext`, so `NOEXT` becomes `NOEXT.B`.

## Usage

```text
inspect F:\NYAFS\Images\public\ancient\trdos-size-matters.trd
load    F:\NYAFS\Images\public\ancient\trdos-size-matters.trd
ls
export  F:\TEMP\out\trdos

build   layout.yaml fresh.trd
store   fresh.trd ramfs trdos
```

## Samples

- `NyaFsTests/Fixtures/trdos/e96info2.trd` — real 16,896-byte image with
  `E96INFO2.B` (12,544 bytes) and `boot.B` (32 bytes).
- `public/ancient/trdos-e96info2.trd` — same image in the corpus.
- `public/ancient/trdos-size-matters.trd` — real 655,360-byte 80-track/
  2-side image with 8 files (`EFFECT.C`, `PAGE0.C` … `PREVIEW.B`).
- Tests: `NyaFsTests/TrDosTests.cs`.
- Written images are validated with an independent catalogue/information
  checker: contiguous allocation, declared lengths, free-sector arithmetic,
  first-free pointer, `0x10` marker and file count.
- A real `trdos-size-matters.trd` rebuilt with `store` keeps the same disk
  type, file count, free-sector count and allocated sector counts, and all
  eight files extract byte-for-byte.
- Extra checks: all four disk types, a full 128-entry catalogue, a 255-sector
  (65 280-byte) file, zero-length files and the real truncated
  `e96info2.trd` fixture round-trip.
