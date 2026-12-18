# NyaFsEBook

E-reader firmware containers. Currently implemented:

- `image.kindle` (aliases `kindle`, `amazon-kindle`, `kindle-update`,
  `kindle-firmware`, `sp01`, `fb01`, `fb02`, `fb03`, `fc02`, `fc04`,
  Priority 120) — Amazon Kindle update packages:
  - optional `SP01` signature envelope (certificate number 0/1/2, signature
    size 128/128/256 bytes);
  - `FC04` / `FD04` / `FL01` OTA V2 (u64 source/target, device list, MD5,
    metadata strings, big-endian length prefixes);
  - `FC02` / `FD03` OTA V1 (u32 source/target, device, optional, MD5);
  - `FB01` / `FB02` recovery (128 KiB header, optional rev-2 fields) and
    `FB03` recovery V2 (128 KiB header, target/platform/board);
  - `CB01` component update (128 KiB header, min/target, SHA-256, component).
  The payload is demunged with the fixed 256-byte substitution table
  (`gtop`, reference `NiLuJe/KindleTool` GPLv3) and exposed as
  `update.tar.gz` (a gzip tar archive). Plain files are read through a lazy
  demunging `IRandomAccessStore`; the payload is only materialized when a
  reader asks for its bytes.
- `image.kobo` (aliases `kobo`, `kobo-update`, `tolino`, `tolino-update`,
  Priority 120) — Kobo / Tolino update ZIP (`PK`, contains `manifest.md5sum`
  and `KoboRoot.tgz` / `upgrade/` entries). Every entry is exposed as a child
  (`KoboRoot.tgz` is inspected as a gzip tar, `upgrade/*/uImage` as kernels,
  `upgrade/*/u-boot.bin` as U-Boot).

## Samples / validation

- Synthetic round-trip tests for Kindle `SP01+FC04`, `FB03`, `FB02`, `FC02`
  and Kobo ZIP (`EBookTests`, 5 tests).
- Real samples (optional via corpus `private/vendor-raw/`):
  - `update-kindle-4.1.3.bin` (SP01 + FC04, payload 1,458,496 B, gzip tar
    update with 5 entries: `*.dat`, `*.ffs`, `999999999-reboot.ffs`,
    `rootfs_md5_list.tar.gz`, `update-patches.tar.gz`);
  - `update-kindle-4.1.2.bin` (SP01 + FC04, payload 154,946 B);
  - `kobo-update-3.17.3.zip` (6 files: `KoboRoot.tgz` 69,910,567 B,
    `manifest.md5sum`, `upgrade/mx50-ntx` and `upgrade/freescale`
    `uImage`/`u-boot.bin`; kernels Linux 2.6.35, U-Boot 2009.08).
- Public sources: `NiLuJe/KindleTool` (GPLv3, format tables and headers),
  `BotoX/Dahua-Firmware-Mod-Kit`-style public mirrors for samples; Kobo
  firmware mirror <https://kfw.storage.pgaskin.net/>.

## Limitations

- Read-only; signatures/hashes are reported, not verified or regenerated.
- Amazon encrypted/signed payloads are not separately decrypted (Kindle update
  payload is only obfuscated and becomes gzip tar after demunging).
- Kobo/Tolino update ZIP entries are decompressed in memory.
- Not implemented yet: Nook signed Android OTA ZIP (standard ZIP archive,
  handled by `archive`), Onyx Boox `.upx` (AES-128-CFB with public per-model
  keys, no real sample validated), PocketBook is in `NyaFsPocketBook`.
