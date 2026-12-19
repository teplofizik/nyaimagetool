# Dashcam firmware

## Novatek NVTPACK (`image.nvtpack`)

Newer Novatek-based dashcams (Viofo A119 V3 / A329S, 70mai A810S, ...) use the
`NVTPACK_FW_HDR2` container. Implemented in `Plugins/NyaFsNovatek`
(`NvtPackImage.cs` + `NyaFsNvtPackPlugin.cs`), aliases `novatek-nvtpack`,
`nvtpack`, `novatek-fw`, `nvt-fw`, Priority 110, read-only.

```text
0x00  16  GUID 07 2E 01 D6 BC 10 91 4F B2 8A 35 2F 82 26 1A 50
0x10  u32 version         0x16071515
0x14  u32 header size     0x80 (offset of the partition table)
0x18  u32 partition count
0x1C  u32 total file size
0x20  u32 checksum method 0
0x24  u32 checksum value  (low 16 bits, field zeroed when summing)
0x80      partition table: count × { u32 offset; u32 size; u32 id }
```

Partitions are exposed as lazy children `part<id>.bin`; the plugin reports
`partitionN=id=... offset=... size=...` options and a `checksum` option.
The whole-file Novatek checksum is validated:

```text
sum over little-endian u16 words with 0x24 zeroed:
    (sum(words) + n*(n-1)/2) mod 65536
stored low16 @0x24 == (0 - sum) & 0xFFFF
```

### CKSM partitions

Rootfs/app partitions are wrapped in a 0x40-byte header:

```text
0x00 "CKSM"
0x04 u32 version 0x16040719
0x08 u32 0
0x0C u32 checksum (low 16 bits used, field zeroed when summing)
0x10 u32 data offset (0x40)
0x14 u32 data length
0x18 u32 0
0x1C u32 9
```

The same 16-bit checksum is checked over the whole CKSM partition (field
@0x0C zeroed). The plugin strips the CKSM header, so the child `part<id>.bin`
is the actual payload (often `UBI#` or `BCL1`) and nested plugins (`image.ubi`
/ `image.bcl1`) detect it automatically.

### Real samples verified

- **Viofo A119 V3** `FWA119V3.bin` (5,675,528 B, public download
  `https://viofotech.com/download/firmware/A119V3/FWA119V3.bin`, copied to
  corpus as `private/vendor-raw/dashcam-viofo-a119v3.bin`):
  version `0x16071515`, 4 partitions ids 1/2/3/6:
  - `part1.bin` 0xA58 B @0xB0 (raw meta/config),
  - `part2.bin` 0x4FC5E0 B @0xB08 → `image.bcl1` (13,565,940 B decompressed),
  - `part3.bin` 0x41B68 B @0x4FD0E8 → `image.uboot` (U-Boot 2014.07,
    build Oct 31 2024),
  - `part6.bin` 0x2ADB8 B @0x53EC50 → `image.bcl1` (422,080 B).
  Whole-file checksum `0x681b` valid.
- **70mai A810S** `FW98529A.bin` (106,137,484 B, public repo
  `350d/70Mai_A810S_Firmware`, copied as
  `private/vendor-raw/dashcam-70mai-a810s.bin`): version `0x16071515`,
  7 partitions ids 1/2/3/5/8/9/10; ids 8/9/10 are CKSM-wrapped (checksums
  `0x3be1`/`0xe05c`/`0xc82b` valid). Payloads: id8 → `BCL1`, id9/id10 →
  `UBI#`. Whole-file checksum `0xb522` valid.
- **Viofo A329S** `FWA329S.bin` (93,684,808 B, public Viofo support):
  documented by `ryjones/ViofoFirmwareThingy`; same GUID/format, 10 partitions
  (fdt/atf/uboot/kernel/rootfs/app...). Not copied to the corpus.
- **Older Viofo A129** `FWA129.bin` is a plain `BCL1` container and is already
  handled by `image.bcl1`.

## Other dashcam formats

- **Novatek BCL1** (older SJCAM/Viofo A129/etc.) — existing `image.bcl1`
  decompresses Mona LZ and exposes `firmware.bin`; the decompressor now
  validates match source bounds and `GetImages` catches malformed streams so
  inspecting an unusual firmware does not crash the inspector.
- **Garmin Dash Cam** `.gcd` / `.rgn` — already handled by `Plugins/NyaFsGarmin`.
- **70mai A800S** `FW_DR2800.bin` starts with a plain U-Boot text script
  (`#PackTime ...`) followed by image data — not NVTPACK; not implemented yet
  (future package/script format).
- **CCTV DVR/NVR** (separate from car dashcams): Hikvision (`image.dav`),
  Dahua, Reolink `.pak` and generic disk/NAND/UBI/SquashFS images are already
  covered by existing plugins; Xiongmai/generic NVR firmware remains
  vendor-specific/encrypted.

## Corpus and tests

Corpus samples: `private/vendor-raw/dashcam-viofo-a119v3.bin`,
`private/vendor-raw/dashcam-70mai-a810s.bin`.

`NyaFsTests/NvtPackTests.cs`: synthetic NVTPACK header/partition table, raw +
CKSM partitions, checksum validation, bad header/CKSM/GUID/truncation
rejection, and real Viofo A119 V3 + 70mai A810S samples (including nested
`bcl1` detection) when present in the corpus.
