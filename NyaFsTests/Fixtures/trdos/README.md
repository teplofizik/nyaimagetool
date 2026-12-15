# TR-DOS fixture

`e96info2.trd` is a real ZX Spectrum TR-DOS image from
<https://github.com/moroz1999/zx-files> (`samples/E96INFO2.TRD`), 16,896
bytes (66 sectors; a truncated 80-track/2-side image that still contains its
two files).

- `E96INFO2.B` — BASIC program, 49 sectors, 12,544 bytes exposed.
- `boot.B` — BASIC program, 1 sector, 32 bytes exposed.

The catalogue is at 0, the disk-information sector at `0x800` (type 22,
2 files, label `E96INFO2`), and file data starts at track 1.

The same file is in the regression corpus as `public/ancient/trdos-e96info2.trd`.
The full-size 640 KiB sample `public/ancient/trdos-size-matters.trd` has
8 files (`EFFECT.C`, `PAGE0.C`, `PAGE1.C`, `PAGE2.C`, `PAGE7.C`, `PAGE4.C`,
`PAGE6.C`, `PREVIEW.B`).
