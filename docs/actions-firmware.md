# Actions Semiconductor firmware (digital photo frames)

Plugin project `Plugins/NyaFsActions` implements three related formats used by
cheap Actions-based digital photo frames (Micca M1003Z / M1503ZM / N7 / N8 /
N10 / M123A-M and similar):

- `image.actions-firmware` (`actions-firmware`, `actions-eztool`, `eztool`) —
  ActionsFirmware / EZTool package (`AMAMUPUP.bin`);
- `image.actions-lfi` (`lfi`, `actions-lfi`, `atj-lfi`) — Actions LFI firmware
  filesystem (`55 AA F0/F2 0F`), also auto-detected as the `FIRM` section;
- `image.actions-fwu` (`actions-fwu`, `actions-upg`, `fwu`, `upg`) — Actions
  FWU encrypted update container (`fwimage.upg`).

All three are read-only. Magic is detected automatically, and the format can
be forced with `load file all actions-firmware|actions-lfi|actions-fwu`.

```text
inspect AMAMUPUP.bin
inspect fwimage.upg
load AMAMUPUP.bin all actions-firmware
```

## ActionsFirmware / EZTool (`AMAMUPUP.bin`)

Little-endian package header:

| Offset | Field |
|---|---|
| `0x00` | `"ActionsFirmware\0"` (16 bytes) |
| `0x10` | `"EZToolVer:v1.06\0"` (16 bytes) |
| `0x20` | `"CHECKSUM\0"` + zero padding (16 bytes) |
| `0x30` | u32 table offset (`0x40`) |
| `0x34` | u32 data size (`file length - table offset`) |
| `0x38` | u32 reserved (`0`) |
| `0x3C` | u32 sum32 of bytes `[tableOffset, EOF)` (plain sum of LE u32 words) |
| `0x40` | 32-byte section records until an empty name: `name[16]`, u32 offset, u32 size (for regular sections), u32 actual FIRM size/flags, u32 flags |

Sections are exposed as lazy children (`ADECadfus.bin`, `ADFUadfus.bin`,
`HWSChwsc.bin`, `N080fwsc.bin`, `N080mbrec.bin`, `N080brec.bin`, `FIRM.bin`).
`FIRM` is an LFI filesystem: `inspect` shows all of its files
(`FIRM.bin/PHOTO.APP`, `FIRM.bin/CALENDAR.APP`, `FIRM.bin/UPGRADE.DRV`, ...).
The package checksum is validated; corrupted/truncated images are rejected.

## Actions LFI filesystem

LFI starts with `55 AA F0 0F` (newer variant, e.g. ATJ2157) or `55 AA F2 0F`
(older Actions photo-frame firmware). The version string follows at `+0x04`
and the directory starts at `+0x200` (up to 240 entries of 32 bytes):

- `name[11]` — 8.3, space padded;
- `+0x10` u32 offset in 512-byte sectors relative to the LFI start;
- `+0x14` u32 length;
- `+0x1C` u32 sum32 of the file data.

Checksums are plain sums of little-endian words:

- newer (`f0`): directory sum32 at `+0x10` over `0x200..0x1FFF`; header sum16
  at `+0x1FE` over bytes `0..0x1FD`;
- older (`f2`): directory sum32 at `+0x1C` over `0x200..0x1FFF`; `+0x18`
  contains the constant `0x11011DE1`.

Every file is exposed as a lazy child window; directory and file checksums are
validated. A standalone LFI image or the `FIRM` section can be loaded directly.

## Actions FWU (`fwimage.upg`)

| Offset | Field |
|---|---|
| `0x00` | signature `11 22 33 44 55 66 77 88 99 AA BB CC DD EE FF 75` (16 bytes) |
| `0x10` | u32 firmware size (multiple of block size) |
| `0x14` | u32 block size (`512`) |
| `0x18` | u8 crypto version (`0x7E` = ATJ227X/ATJ2127 v3; also `0x0D`/`0x0E` = ATJ213x) |
| `0x19` | u8 variant (`0xE1` for `0x7E`, `0xD0` for `0x0D`/`0x0E`) |
| `0x1A` | 16-byte version descriptor (`signature2`) |
| `0x200` | encrypted update blocks |

The reader validates the signature, block geometry and size and reports
version, crypto family, block count, payload offset and descriptor. The FWU
body is vendor-encrypted (EC/permutation block cipher, see Rockbox
`atjboottool` / `ATJ227X_firmware_tools` `fwu.c`), so the payload is not
decrypted and there are no children from this container yet.

## Real samples and validation

Public Micca support downloads (fetched 2026-12-19) gave real photo-frame
firmware:

- Micca M1503ZM firmware `20151111-1` — `AMAMUPUP.bin` (3,076,096 bytes,
  ActionsFirmware EZTool v1.06, 7 sections, FIRM 2,990,080 bytes, LFI variant
  `f2` version `0000.0000.201`, 89 files including `PHOTO.APP`,
  `CALENDAR.APP`, `UPGRADE.DRV`); copied to corpus as
  `private/vendor-raw/micca-m1503zm-AMAMUPUP.bin`.
- Micca M1003Z firmware `20150428-1` — `AMAMUPUP.bin` (3,270,144 bytes, same
  layout, 7 sections, LFI 90 files) — verified with the same parser.
- Micca N7 firmware `180731` — `fwimage.upg` (6,413,824 bytes, FWU version
  `0x7E`, block size 512, 12,526 blocks, encrypted); copied as
  `private/vendor-raw/micca-n7-fwimage.upg`.
- Micca M123A-M and M1503ZM-PF `fwimage.upg` (FWU `0x7E`) — same header and
  exact `file length = block size + firmware size` relationship.

`NyaFsTests/ActionsFirmwareTests.cs` covers synthetic EZTool + LFI `f2`,
LFI `f0` (including header/directory/file checksum behavior), FWU metadata,
bad checksum/truncation rejection, and the real Micca M1503ZM + N7 samples when
present in the corpus.

Sources: Micca support pages / firmware ZIPs (`miccatron.com`), Rockbox
`atjboottool` / `ATJ227X_firmware_tools` (`fwu.c`, GPL-2.0) and
`zanzipanzi/atj2157-player-toolkit` (`lfi_tool.py` format description).
