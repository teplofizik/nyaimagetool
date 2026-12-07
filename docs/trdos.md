# TR-DOS (ZX Spectrum)

TR-DOS is the disk operating system used by the ZX Spectrum +3 and by
Beta Disk Interface clones. A `.trd` file is a raw byte dump of the disk
surface: 256-byte sectors, 16 sectors per track.

- Plugin: `fs.trdos` (aliases `tr-dos`, `trd`, `zx-spectrum`, `zx`),
  **read-only**.
- Code: `Plugins/NyaFsAncientFs/TrDos{Reader,FilesystemPlugin}.cs`.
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
the 8-byte label.

Length handling follows the reference parser:

- `B` (BASIC): `programWithVariablesLength`; trusted only if it occupies the
  declared sector count, otherwise the whole allocation is exposed.
- `C` (code) and unknown extensions: declared length with the same sector
  check.
- `D` (data array): declared array length.
- `#` (print): declared length, at least 4096 bytes.

Deleted entries (first byte `0x01`) are skipped. The reader is flat; TR-DOS
has no directories or permissions.

## Usage

```text
inspect F:\TEMP\Images\public\ancient\trdos-size-matters.trd
load    F:\TEMP\Images\public\ancient\trdos-size-matters.trd
ls
export  F:\TEMP\out\trdos
```

## Samples

- `NyaFsTests/Fixtures/trdos/e96info2.trd` — real 16,896-byte image with
  `E96INFO2.B` (12,544 bytes) and `boot.B` (32 bytes).
- `public/ancient/trdos-e96info2.trd` — same image in the corpus.
- `public/ancient/trdos-size-matters.trd` — real 655,360-byte 80-track/
  2-side image with 8 files (`EFFECT.C`, `PAGE0.C` … `PREVIEW.B`).
- Tests: `NyaFsTests/TrDosTests.cs`.
