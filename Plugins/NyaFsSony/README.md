# NyaFsSony

Sony camera firmware containers, validated on the A6000 / A6300 (BIONZ,
CXD90014) family.

## Plugins

- `image.sony-dat` (aliases `sony`, `sony-firmware`, `fdat`) — official camera
  update file (`FirmwareData_ILCE6000V321.dat`).
  - DAT chunk container (`89 55 46 55 0D 0A 1A 0A`): `DATV`, `PROV`, `UDID`,
    `FDAT`, `DEND` + CRC32.
  - FDAT (`UDTRFIRM`) is decrypted with the 3rd-generation double-AES crypter
    (`CXD90014`); the FDAT header is CRC32-checked.
  - Exposes `firmware.tar` (the camera firmware tree) and `updater.img`
    (cramfs with the updater body).
- `image.tpzl` (aliases `lzpt`, `sony-tpzl`) — partition images used inside the
  update (`nflasha3`, `nflasha5`, `nflasha7`, `nflasha15`, `nflasha16`).
  - `TPZL` header, `(offset, size)` TOC, independent 64 KiB blocks.
  - Each block holds 16 records of 4096 bytes: stored (`0F 00 <size>`) or Sony
    LZ77 (`F0 ...`).
  - Exposes the decompressed `partition.bin` so cramfs / raw payloads are
    detected by the normal pipeline.

Read-only. DAT/FDAT signing and TPZL rebuilding are not implemented; apply the
same alignment/record rules as the vendor if you rebuild one (see the reference
below).

## Usage

```
inspect FirmwareData_ILCE6000V321.dat
load.sub FirmwareData_ILCE6000V321.dat firmware.tar
load.sub FirmwareData_ILCE6000V321.dat updater.img
export extracted

inspect nflasha15
load.sub nflasha15 partition.bin
```

The update file is normally inside the vendor installer (EXE/DMG). Extract
`FirmwareData_*.dat` first (7-Zip or `fwtool.py unpack`); `.exe`/`.dmg`
wrappers are not handled here.

## References

- <https://github.com/ma1co/fwtool.py> (MIT) — DAT/FDAT format, crypter keys,
  LZ77 reference.
- <https://github.com/RafalB82/sony-a6000-re> — firmware layout and TPZL rules.
- <https://github.com/nicolvus/a6000-fw-decomp> — TPZL decoder and hardware
  constraints.

See `FORMAT.md`.

## Samples

- Reference tools: https://github.com/ma1co/fwtool.py and https://github.com/nicolvus/a6000-fw-decomp. Fixtures: `NyaFsTests/Fixtures/sony`, corpus `sony/*`. Tests: `SonyTests`.
