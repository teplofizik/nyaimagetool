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

## 70mai A800S / MStar PackTime (`image.packtime`)

`FW_DR2800.bin` (55,636,051 B, `350d/70Mai_A800S_Firmware` release
`2.2.31ww`) is a different 70mai/MStar format:

- text U-Boot upgrade script at offset 0:
  `#PackTime 20260824145138,spinand`, `# File Partition: cis.es` ... and
  `% <- this is end of script symbol` (script is 2,696 bytes, padded 0xFF
  up to 0x4000);
- the script's `fatload ... $(SdUpgradeImage) <size> <offset>` arguments
  locate the partitions (70mai generator writes size first, then offset);
- actual layout:

| Child | Offset | Size | Kind |
|---|---|---|---|
| `script.txt` | 0x0 | 2,696 | U-Boot script |
| `cis.bin` | 0x4000 | 0x5200 | 40× `MSTARSEMIUSFDCIS` CIS records + 0x200 trailer |
| `ipl.bin` | 0xa000 | 0x4dd0 | ARM IPL (`IPL_`) |
| `ipl_cust.bin` | 0xf000 | 0x5120 | ARM IPL (`IPLN`) |
| `uboot.bin` | 0x15000 | 0x34954 | uImage (compressed U-Boot) |
| `kernel.bin` | 0x4a000 | 0x215217 | uImage Linux (`KL_LX409`) |
| `rootfs.bin` | 0x260000 | 0x6f0a78 | gzip cpio initramfs (14,892,544 B unpacked) |
| `misc.bin` | 0x951000 | 0x160000 | misc data |
| `customer.bin` | 0xab1000 | 0x2738000 | SquashFS 4.0 (41,123,840 B, padded) |
| `edog.bin` | 0x31e9000 | 0x193000 | raw UBIFS (`31 18 10 06`) |
| `miservice.bin` | 0x337c000 | 0x193000 | raw UBIFS |

The file ends with a plain-text footer
`12345678#PackTime 202608 MYMD5=c495544e3b33663820a85e2ad0129b46 FILE_SIZE=55635992`.

Plugin project `Plugins/NyaFsMStar` (`MStarPackImage.cs` +
`NyaFsPackTimePlugin.cs`), format `image.packtime`, aliases `packtime`,
`mstar-pack`, `70mai-fw`, `70mai-firmware`, `sd-upgrade`, Priority 110.
It exposes `script.txt` and named partitions as lazy windows; `inspect` shows
`uboot.bin`/`kernel.bin` as legacy uImage, `rootfs.bin` as gzip cpio,
`customer.bin` as SquashFS and `edog.bin`/`miservice.bin` as UBIFS. Options:
`format=70mai-pack`, `pack-time`, `storage`, `partitions`, `script-size`,
`my-md5`, `file-size`, `partitionN=name=... offset=... size=... type=...`.

## Other dashcam formats

- **Novatek BCL1** (older SJCAM/Viofo A129/etc.) — existing `image.bcl1`
  decompresses Mona LZ and exposes `firmware.bin`; the decompressor now
  validates match source bounds and `GetImages` catches malformed streams so
  inspecting an unusual firmware does not crash the inspector.
- **Ambarella FwMod / AmbaSysFW** (H22 action cameras/dashcams: AKASO Brave 8,
  SJCAM SJ8 Pro, Firefly X) — `image.ambarella-fw` in `Plugins/NyaFsAmbarella`;
  H22 ROMFS payloads supported by `fs.ambarella-romfs` (`layout=h22`). See
  `docs/ambarella.md`.
- **Garmin Dash Cam** `.gcd` / `.rgn` — already handled by `Plugins/NyaFsGarmin`.
- **70mai A800S** `FW_DR2800.bin` starts with a plain U-Boot text script
  (`#PackTime ...`) followed by MStar CIS/IPL/uImage/SquashFS/UBIFS data —
  now supported by `image.packtime` (`docs/dashcams.md`).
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
