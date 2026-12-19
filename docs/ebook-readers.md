# E-reader firmware

NyaFs supports e-reader update containers in addition to the generic
filesystem/kernel pipeline. All formats are read-only.

## Amazon Kindle (`image.kindle`)

`Plugins/NyaFsEBook/KindleUpdateImage.cs` + `NyaFsKindlePlugin.cs`.

- Optional `SP01` signature envelope: 4-byte magic + 60-byte signature header
  (certificate number at offset 4: 0/1 = 128-byte signature, 2 = 256-byte
  signature) + signature; the inner update starts after it.
- `FC04` / `FD04` / `FL01` (OTA V2): 18-byte fixed block (u64 source, u64
  target, u16 device count), device list (u16 each), 36-byte block
  (critical, padding, obfuscated MD5[32], u16 metadata count), metadata
  strings (u16 big-endian length + demunged bytes).
- `FC02` / `FD03` (OTA V1): 60-byte block (u32 source, u32 target, u16 device,
  optional, unused, obfuscated MD5[32], padding).
- `FB01` / `FB02` recovery and `FB03` recovery V2: 128 KiB header block
  (`FB03`: target u64, MD5, magic1/magic2/minor/platform/header_rev/board;
  `FB02` with header rev 2 uses the same rev-2 fields; older recovery uses
  magic1/magic2/minor/device).
- `CB01` component: 128 KiB header block (min/target u64, SHA-256[64],
  component, platform, header rev, device count/list).
- Payload: every byte is mapped through the fixed 256-byte substitution table
  `gtop` (`KindleTool` `kindle_table.h`), which yields a gzip tar archive.
  Exposed as child `update.tar.gz` through a lazy demunging
  `IRandomAccessStore`; subsequent gzip/tar/kernel detection is handled by the
  regular pipeline.

Real public samples: Kindle 4.1.2/4.1.3 `Update_kindle_*.bin` (`SP01+FC04`,
gzip tar with update `.ffs`/`.dat` files) — see `EBookTests`. A 260 MB
Kindle 8th 5.16.2.1.1 sample was inspected via HTTP range and confirmed as
`SP01` (cert 2) → `FB03` (128 KiB header) → gzip tar payload, but is not
stored in the corpus.

Reference: `NiLuJe/KindleTool` (GPLv3, `convert.c`, `kindle_tool.c`,
`kindle_tool.h`, `kindle_table.h`).

## Kobo / Tolino (`image.kobo`)

`Plugins/NyaFsEBook/KoboUpdateImage.cs` + `NyaFsKoboPlugin.cs`.

Kobo and Tolino updates are regular ZIP archives with `manifest.md5sum` and
either `KoboRoot.tgz` or `upgrade/<platform>/{uImage,u-boot.bin}`. The plugin
exposes every entry as a child; `KoboRoot.tgz` is inspected as a gzip tar and
the `uImage`/`u-boot.bin` files are handled by the standard kernel/U-Boot
readers.

Real sample: `kobo-update-3.17.3.zip` (73,406,832 bytes, 6 entries:
`KoboRoot.tgz` 69,910,567 bytes, `manifest.md5sum`, `upgrade/mx50-ntx` and
`upgrade/freescale` `uImage`/`u-boot.bin`; Linux 2.6.35 kernels and U-Boot
2009.08). Mirrors: <https://kfw.storage.pgaskin.net/>.

## Other readers

- PocketBook `SWUPDATE.BIN` — existing `image.pocketbook` plugin
  (`Plugins/NyaFsPocketBook`).
- Onyx Boox `update.upx` — implemented as `image.boox` (see below).
- Nook SimpleTouch/Color updates are signed Android OTA ZIPs
  (`META-INF/MANIFEST.MF`, `CERT.SF`, `CERT.RSA`, `updater-script`, `system/`),
  usable through the generic `archive` commands.

## Onyx Boox (`image.boox`)

`Plugins/NyaFsEBook/BooxUpdateImage.cs`, `BooxKeys.cs` +
`NyaFsBooxPlugin.cs`.

- `update.upx` has no magic; it is a ZIP encrypted with AES-128-CFB
  (128-bit segments) with a per-model 16-byte key/IV. The plugin detects only
  by `.upx` extension (or explicit format `boox`), tries the public 115-model
  key database from `Hagb/decryptBooxUpdateUpx` (`BooxKeys.csv`, WTFPL; also
  ported by `PeronGH/boox-decrypt`), decrypts the first 16 bytes and matches
  the ZIP local header `PK\x03\x04` + plausible version-needed byte.
- CFB-128 random access is implemented in `BooxCfbDecryptStore`
  (`P_i = C_i XOR AES-ECB-Encrypt(C_{i-1})`, `C_-1 = IV`), exposed to
  `ZipArchive` through `BooxDecryptStream`. ZIP entries are exposed as lazy
  children through `BooxZipEntryStore` (deflate decompression on demand);
  entries are not materialized during detection.
- Real firmware check (NovaPro build `3.3.2`, 1,000,319,469 bytes from
  `http://data.onyx-international.cn/api/firmware/update`): first 4 KiB
  decrypts with `NovaPro` key/IV to `PK\x03\x04\n\x00\x00\x08...`; the
  decrypted tail contains EOCD with 1,687 central entries (137,576-byte central
  directory): `boot.img`, `system/build.prop`, `recovery/recovery-from-boot.p`,
  `META-INF/CERT.RSA`, system APKs/libraries, etc. Corpus keeps only the 4 KiB
  header (`boox-novapro-head.upx`) to verify key/model identification; the
  1 GB full image is not stored.
- Limitation: only `.upx` extension/auto explicit format is detected (no
  magic exists); keys for models absent from the public CSV are unsupported;
  inspecting a full 1.8k-entry image emits all ZIP entries and may inflate
  their headers on demand.
