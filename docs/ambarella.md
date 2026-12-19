# Ambarella FwMod / AmbaSysFW firmware

## Format (`image.ambarella-fw`)

Used by Ambarella H22 action cameras and dashcams (AKASO Brave 8, SJCAM
SJ8 Pro / SJ10 Pro, Hawkeye Firefly X, ...). Plugin project
`Plugins/NyaFsAmbarella` (`AmbaFirmwareImage.cs` + `NyaFsAmbarellaPlugin.cs`),
format `image.ambarella-fw`, aliases `ambarella`, `ambarella-fw`, `amba-fw`,
`fwmod`, `ambarella-fwmod`, Priority 115, read-only.

Outer header:

| Offset | Field |
|---|---|
| `0x00` | 32-byte name (zero in AKASO samples) |
| `0x20` | magic `0x8732DFE6` (bytes `E6 DF 32 87`) |
| `0x24` | standard CRC32 (zlib) of bytes `[headerSize, EOF)` |
| `0x28..` | zero padding, optional section table (`0x34` in Brave8; `0x30` in SJ8 Pro) |
| header end | first 256-byte `FwModPartHeader` (`0x230` SJ8 Pro / `0x234` AKASO; found by scanning for the first section magic) |

Each section header (256 bytes, little-endian):

| Offset | Field |
|---|---|
| `0x00` | u32 CRC32 of payload (standard zlib CRC32, validated) |
| `0x04` | u32 version (`0x01010000` in Brave8 samples) |
| `0x08` | u32 build stamp/date |
| `0x0C` | u32 payload length |
| `0x10` | u32 load address |
| `0x14` | u32 flags 1 |
| `0x18` | u32 magic `0xA324EB90` (bytes `90 EB 24 A3`) |
| `0x1C` | u32 flags 2 |
| `0x20..0xFF` | zero padding |

Payload follows immediately and the next header starts at `header + 256 + length`;
the chain must end exactly at EOF. Sections are exposed as lazy children
`sectionN.bin`; payload kinds are detected (`Ambarella ROMFS`, `SquashFS`,
`DTB`, `uImage`, `ELF`, `gzip`, `UBI`/`UBIFS`). Options:
`format=ambarella-fw`, `header-size`, `file-crc`, `sections`, and per section
`sectionN=offset=... payload=... size=... load=... version=... kind=...`.

The plugin deliberately requires the outer magic `0x8732DFE6`, so it does not
shadow the separate private Z-Camera E1 `/ E2` plugins (`image.zcamera` /
`image.zcam-e2`) whose outer header differs.

## Rebuilt ROMFS support (`fs.ambarella-romfs`)

`Plugins/NyaFsAmbaRomfs` now parses all three layouts:

- legacy A7/A9 (`layout=legacy`): `file_count` at +0, magic `0x66FC328A` at +4,
  128-byte entries (`name[116]`, offset, length, magic `0x2387AB76`);
- H22/SJ8/Brave8 (`layout=h22`): magic `0x66FC328A` at +0, `file_count` at +4,
  76-byte entries (`name[64]`, length, offset, crc32), header padded to 6144 B,
  files padded to 2048 B. File CRCs are validated (`AmbaRomfsFile.CrcValid`).
- SJ10 Pro (`layout=sj10`): same magic/count order, 268-byte entries
  (`name[256]`, length, offset, crc32), header padded to `0x22000` (2048×68),
  files padded to 2048 B; auto-detected after the 64-byte name layout.

This makes the Ambarella ROMFS sections of Brave8/SJ8 images readable directly
through `image.ambarella-fw` → `section1.bin`/`section2.bin`
(`[Filesystem/ambarella-romfs]`).

## Real samples verified

From `Fexiven/ambarella-firmware-tools` (GPLv3, inspired by Niccolo Rigacci):

- `AmbaSysFW_3.1.bin` (49,622,031 B, corpus
  `private/vendor-raw/ambarella-akaso-brave8-3.1.bin`): header 0x234, outer CRC
  `0x03643a88` valid, 6 sections:
  - `section0.bin` — raw ARM/RTOS payload 18,817,504 B @ load `0x20000`;
  - `section1.bin` — Ambarella ROMFS H22, 3 files (`orccode.bin` 3,077,036 B,
    `orcme.bin` 381,532 B, `default_binary.bin` 400,832 B), all CRCs valid;
  - `section2.bin` — Ambarella ROMFS H22, 92 files (`bitmaps.bin`, `fonts.ttf`,
    `strings.bin`, ...), all CRCs valid;
  - `section3.bin` — raw DSP/ARM payload 5,910,432 B @ load `0x3c608000`;
  - `section4.bin` — SquashFS 4.0 (13,815,808 B);
  - `section5.bin` — flattened device tree (24,155 B).
- `AmbaSysFW_2.4.bin` (49,485,007 B, corpus
  `private/vendor-raw/ambarella-akaso-brave8-2.4.bin`): header 0x234, outer CRC
  `0xd18af76b` valid, 6 sections (same layout/content families).

`inspect` on 3.1 shows the root `[Unknown/ambarella-fw]`, `section1/2` as
`[Filesystem/ambarella-romfs]`, `section4` as `[Filesystem/squashfs]` and
`section5` as `[Devtree/dtb]`.

SJCAM H22 samples (`G:\TEMP\sjcam` zips, copied to corpus):

- `SJ8Pro_V1.5.2APW_20250513-cfn.zip` → `SJ8_FWUPDATE.bin` (53,441,848 B, corpus
  `sjcam-sj8pro-cfn-1.5.2.bin`), header 0x230, outer CRC `0x62a51a71`, 5 sections
  (ROMFS H22 ×2 + data + SquashFS); `SJ8Pro_V1.5.2APW_20250513-RTW.zip` →
  `SJ8RTW_FWUPDATE.bin` (corpus `sjcam-sj8pro-rtw-1.5.2.bin`), CRC `0xf42e70f8`.
- `SJ10Pro_DualScreen_RTL_V1_1_V1.1.8_20250703.zip` →
  `SJ10PRO_RTL_FWUPDATE_V1_1.bin` (52,630,392 B, corpus
  `sjcam-sj10pro-rtl-1.1.8.bin`), header 0x230, outer CRC `0x808c08b4`, 5 sections
  with ROMFS `layout=sj10` (3 + 55 files, all CRC valid), raw code, SquashFS;
  `section1/2` now show `[Filesystem/ambarella-romfs]` instead of a false CBM
  match.

The archives contain a 16-byte `.ch` MD5 checksum sidecar (four little-endian
u32 words); the firmware `.bin` inside is extracted with the normal ZIP
archive command (`archive list` / `archive load`).

## Tests

`NyaFsTests/AmbaFirmwareTests.cs`: synthetic AmbaSysFW with H22 ROMFS section,
section/file CRC validation, malformed/truncated rejection, real Brave8 samples
(2.4 / 3.1), and real SJCAM SJ8 Pro (H22 ROMFS) + SJ10 Pro (SJ10 ROMFS)
samples; `NyaFsTests/AmbaRomfsTests.cs` covers legacy ROMFS.
