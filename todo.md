# TODO

## Streaming (done, NyaFs 1.3.0)
All built-in filesystem writers implement `IFilesystemStreamBuilder`; NAND/disk
slots and multi-volume UBI stream via `PlanSlot.WriteData`/`RegionStream`/
`PebStore`. Remaining: FIT/Android/CIMG and vendor containers as large slots
still use the `byte[]` fallback (see `docs/build_plan.md`, «Ограничения»).

## Filesystems
CPIO: (done)
* `CpioFsBuilder` now supports `070702` and raw-record preservation
  (`Raw(CpioNode)`); `NyaFsSwupdate/SwuWriter` uses the shared builder.
  Byte-identical unchanged SWU and dirty-payload rebuilds are covered by tests.
* `SwuWriter` also refreshes `filename`/`sha256` pairs in `sw-description`
  for changed payloads and can re-sign `sw-description.sig` via
  `set container swu.sign-key <profile>`; without a profile it emits a stale-signature warning.
CramFS Big Endian (done)
VFAT, EXT3/EXT4 base (done)
ISO9660 (done)
exFAT (done)
EROFS (reader: uncompressed, LZ4/LZMA/DEFLATE/Zstd, big pcluster, ztailpacking, chunks, fragments; writer: LZ4 compact 4B/2B + big pcluster + ztailpacking + whole-file/tail fragments + inline/shared/long-prefix xattrs with plain fallback; CLI options)

F2FS writer (reader+writer ready; NyaFs 1.0.4x):
* compression: ZSTD/LZ4/LZO/LZORLE done (`set ramfs f2fs.compression zstd|lz4|lzo|lzorle`).
  LZORLE now uses a real LZO1X-RLE stream (`LZO1xRleCompressor`), including zero runs; the decoder handles the `17,1` RLE bitstream header.
* compression supports inode + 2 direct nodes + 2 indirect + double-indirect;
  cluster size configurable: `set ramfs f2fs.compression.cluster 16K|32K|...|1M`
  (log 2..8, fixed previously at log=2/16 KiB).
* unified raw-stream API in `ImageFormat.Compressors` — **optional refactor, not planned**:
  implementations exist (`Lz4Raw`, NyaLZO raw LZO/LZO-RLE, `ZStd` frame) and F2FS
  selects them directly. Revisit only if adding a new F2FS algorithm or
  plugin-based compressors for F2FS.

Detection of filesystem limitations before writing! Uid/Gid, mode.
Scan filesystem: detect elf arch, etc...

## Packages (done; NyaFs 1.3.1)
One package = one file: gzip/zstd(tar) with `PACKAGE` control (key: value, unknown
keys preserved — extensible) and a `data/` tree. Commands:
`pkg info`, `pkg add`, `pkg create` (fs subtree), `pkg createdir` (local dir),
`pkg adddir` (dependency/conflict resolve from a directory), `pkg meta`
(set/remove metadata and repack).
Done:
* xattr via PAX `SCHILY.xattr.*`; long paths (GNU long name); special files
  (char/block/fifo) supported.
* richer metadata: `depends`/`conflicts`/`provides`, version operators
  `>= <= = > <`, circular-dependency detection, `provides` in both installed-DB
  checks and candidate resolution.
* create from a local directory (CLI) and compression choice `gzip|zstd`.
Remaining (not planned): package repository/index; single `pkg add` does not
auto-resolve dependencies by design — use `pkg adddir`.

## Not supported (later)

### Filesystems
EXT3/EXT4, XFS, Minix, NTFS and HFS are implemented; CP/M and MFS are external plugins; Btrfs is not implemented.

UBIFS: reader + writer.

### Compression
- LZO write (lzop container) — implemented (LZO1X-1 + Adler32).
- Brotli, lzip (.lz), compress (.Z), 7z/LZMA2-container, zpaq, rzip — not implemented.
- XZ write via NyaXZ is LZMA2-only: no BCJ/delta filters, full-reset chunks
  (lower ratio than native xz). Read side handles LZMA2, BCJ, Delta and verifies
  CRC32/CRC64/SHA-256.
- XZ decompression: NyaXZ uses its own stateful LZMA2/XZ decoder (no SharpCompress)
  — multi-block, LZMA2 continuation and uncompressed chunks, BCJ/Delta filters,
  verified CRC32/CRC64/SHA-256. Concatenated `.xz` streams after the first one are
  ignored.
- NyaFs no longer references SharpCompress: SquashFS/CramFS zlib uses SharpZipLib
  (already required for BZip2/ZIP) and SquashFS xz uses NyaXZ.
- Keenetic/ZNBG writer: SquashFS compression and block size from the source image
  are preserved in NyaFs 1.4.6+ (xz + 512 KiB in the tested 2.04 image), so a
  dirty rootfs can be rebuilt in place. TLV.NDM signatures are still not verified
  (read-only).

### Archives (deferred, not needed now)
`archive` supports ZIP and TAR (including compressed TAR). 7z and RAR are not
implemented; no current need.

- 7z read-only: SharpCompress (MIT) covers solid blocks, encoded headers,
  BCJ/BCJ2 filters and AES. Low/medium effort; ~0.5-1 day for a basic plugin.
- RAR read-only: SharpCompress covers RAR4/RAR5 basics, but solid/encrypted
  headers, multi-volume and recovery records vary by archive; ~1-2 days basic,
  more for robust coverage.
- Integration: `SevenZipArchivePlugin` (`.7z`) and `RarArchivePlugin` (`.rar`)
  plus `GetArchives`/help/tests; the `archive` command needs no changes for
  single-file archives.
- Blockers/decisions before implementation:
  - `ArchivePlugin.Open(byte[])` is single-file; multi-volume `.7z.001` /
    `.partN.rar` needs a source abstraction or explicit rejection.
  - no password support in `archive`; add `set archive.password` or an optional
    argument (needed for encrypted 7z headers before `list`).
  - SFX `.exe` and exotic filters are separate edge cases.
- Do not implement writing: RAR is proprietary; 7z write is unnecessary.
- Tests when done: plain/solid 7z, RAR4, RAR5, broken archive.

### Composite / vendor images
OpenWRT.
D-Link SHRS (DIR-3040): private decryptor done (`NyaFsDLinkEncrypted`, SHRS/AES-128-CBC, SHA-512 checks; key not public). Remaining: signature verification, safe re-encrypt/re-sign (dlink-decrypt has an encrypt mode but signatures are fake), and corpus samples.
D-Link: reader for WRGG/WRGN/HDR0/cr6b/uImage done (WRGG + WRGN expose their embedded squashfs 2.x rootfs; cr6b rootfs offsets 0x05000000/0x06000000/0x0a000000/0x0c000000 covered). `DLK6` section container is also done (`image.dlink-dlk`: DIR-140L/506L/510L/640L, early DWR-921; rootfs/web/app SquashFS sections, kernel section stays vendor-compressed). Remaining: HDR0 payload decryption (keys), the `BDCO` body codec (DI-1750/DI-2630/DI-3660; container header is parsed by `image.bdco`, the payload is exposed verbatim — LZSS/LZJB/LZNT1/LZ4/LZF/FastLZ/LZO1X/deflate/LZMA/bzip2 all rejected, see `Plugins/NyaFsDLink/SURVEY.md`), RU signature verification/regeneration (MD5 + salts), and write support for uImage+rootfs images. `encrpted_img` (DIR-X) and `encimg` (DIR-822/842/850L, DAP-1665/2610, DIR-2610) from `devttys0/delink` are implemented (`image.dlink-encrpted`/`image.dlink-encimg`, round-trip tested, no vendor samples yet). Still unimplemented: `MH01`/`R95` cameras, TLV, DAP-1610 — until real samples show up.
Keenetic: legacy ZNBG reader/writer done; `TLV.NDM` reader (marker, 0x20000 block,
tags 1/0x12/17, kernel/tlv/rootfs) implemented from the SDK `unpack.sh` and
validated on real KN-1010 3.09/4.03/5.02, KN-1811 5.02, KN-3710/KN-2310/KN-2110 5.02. Signature (`ndmfw`)
is not verified; TLV images are read-only. Remaining: test other models/platforms
and long-term signature handling.

### Fujifilm `FPUPDATE.DAT` (research, deferred)
Read-only segment layout + extract; no current need.

- Public `fujihack` has no DAT parser; `fffw/ffun` (split/decompress/rebuild DAT,
  ELF conversion, Linux subsystem) is unpublished.
- Known from the wiki: header = `type` (model-code size), `code[]`, `version1/2`,
  `checksum`, `device_type`; payload is bitwise NOT (`~`); checksum is a simple
  byte sum. `type`/model determines the header layout.
- `ffun` notes: DAT is split into segments, compressed segments are decompressed,
  Linux can be extracted; ELF includes ARM only (RL78/IBIS, DSP, video codecs,
  AI are separate cores/subsystems).
- First step: recognize header + bit-flip, expose segments as Unknown children
  with `role`/`arch`/`load address`/`compression`/`checksum` metadata and
  `archive`-like extract; nested Linux/SquashFS then loads through normal
  recursion. Writer only after the segment table and compressor are understood.
- Needs samples, segment table/compressor details, model/header-size table.
- Do not add Fuji-specific logic to the core; if this is implemented, the generic
  gap is per-child metadata (`ContainedImage.Options`) and a string architecture
  (RL78/IBIS are not in `CPU`).
- License: `fujihack` is GPL-3.0, `fffw` is separate; use findings/specs, do not
  copy code into the MIT core.

### Ewon Flexy `ewonfwr.edf` / `.edfs` (research, deferred)
Read-only decrypt + nested SquashFS; no current need.

- 2019 PTP article (firmware 13.x, old `.edf`): plaintext header, encrypted blob
  starts at `0x140`; Blowfish with a hardcoded key in the Ewon binary, IV in the
  firmware header; CRC32 of the encrypted blob at `0xB0`; a second `CRC16x2` at
  `0xA8` was not reproduced. Decrypted payload is SquashFS (`/opt/ewon`).
- NAND dump is ordinary UBI + rootfs + Ewon SquashFS, already covered by the
  UBI/UBIFS/SquashFS plugins.
- Firmware 15.0+ uses a new `.EDFS` secure image; the article and offsets above
  only cover the old `.edf`. Ewon support pages now offer `.edf` for <15.0 and
  `.edfs` for >=15.0.
- Link availability: the article's old `websupport.ewon.biz` download links are
  dead/TLS-broken; current firmware is behind the HMS/Ewon support product pages
  (no direct public sample). The article contains only header screenshots, no
  sample file, key, parser, or CRC16x2 implementation.
- First step: header parse + list; decrypt only when a key/sample is available.
  Key via KeyStore/plugin keys, IV from the header. Writer blocked by the unknown
  CRC16x2; unchanged images can be passthrough.
- This fits the existing encrypted-composite pattern (TP-Link/D-Link/DJI);
  core changes are not required.

### UEFI firmware FV/FFS (research, deferred)
Read-only firmware-volume extraction; not the same as disk boot.

- UEFI firmware image (SPI/BIOS `.bin`/`.fd`/`.cap`): Firmware Volumes (FV) ->
  FFS files -> sections, GUIDed sections, PE32 modules, Tiano/LZMA compression,
  NVRAM/VSS, capsule updates. Disk ESP is separate: it is just FAT + PE/COFF
  `.efi` files.
- `yeggor/uefi_retool` (MIT, archived): Python `uefi-firmware-parser` + IDA,
  extracts executable images and firmware components; read-only, no writer.
- Read-only FV/FFS parser is feasible (public spec, `uefi-firmware-parser` as an
  oracle); writer is hard (FV/FFS checksums, alignment, compression, signatures,
  capsules) and usually unnecessary.
- First step: list/extract FV/FFS modules as opaque/PE children, preserve raw
  layout; no core changes beyond generic PE metadata.
- Samples: vendor BIOS updates, `uefi-firmware-parser` test corpus, coreboot/
  EDK2 builds. Do not conflate with ESP/GPT/MBR work.

### Bootloader mkimage images (deferred, samples needed)
Not implemented yet (only enum names exist in `ImageType`/`FitHelper`):
`kwbimage`, `imximage`, `imx8image`, `imx8mimage`, `ublimage`, `omapimage`,
`aisimage`, `pblimage`, `mxsimage`, `gpimage`, `atmelimage`, `socfpgaimage(_v1)`,
`x86_setup`, `lpc32xximage`, `rkimage`, `rksd`, `rkspi`, `zynqimage`,
`zynqmpimage`, `zynqmpbif`, `vybridimage`, `tee`, `pmmc`, `stm32image`,
`mtk_image`, `copro`, `sunxi_egon`, `sunxi_toc0`.

Where to get samples/specs:
- `mkimage -T <type>` reference images (header/layout only; payloads are vendor-specific).
- Vendor GitHub releases, OpenWrt firmware selector, Armbian, board vendor update files.
- These are mostly SPL/U-Boot/bootloader images, not kernel/rootfs; a reasonable first
  step is detect + opaque preserve + extract, then editing if a format is understood.
- Already covered but different formats: Rockchip RKFW/RKnano, Allwinner WTY
  (PhoenixSuit), Android boot/vendor_boot, U-Boot FIT/legacy/env.

Done: bare arm64/riscv `Image`, all legacy uImage header types, U-Boot environment
(`env` first-class + commands in `NyaFsUboot`), Android boot v4 (signature preserved),
Android vendor_boot v3/v4, FIT script, TVIP.

### TAR specifics
Hard links (stored as regular files), sparse files, pax extended headers, GNU sparse.

## Bugfix
Root node mode!..

## Boot sectors / arbitrary image elements

- ISO9660: сохранять загрузочный сектор / El Torito boot image как отдельный
  элемент образа, а не терять при `load`/`store`.
- Зависит от общего хранения произвольных (свободных) типов элементов образа.
- Disk boot / ESP: GPT/MBR + FAT already work; `.efi` is just PE/COFF. Remaining:
  PE metadata (machine/subsystem/sections) for reporting and preserving the
  El Torito/hybrid EFI boot image; writer is a normal FAT file replacement.
  This is separate from UEFI firmware FV/FFS parsing.

## Composite Images
Android boot image: v0-4 reader/writer (v4 boot signature preserved)
Android vendor_boot: v3/v4 (fragments/table/dtb/bootconfig; RW)
TVIP firmware
OpenWRT
Legacy uImage: kernel/kernel_noload/ramdisk/filesystem/flat_dt/multi (RW);
standalone/firmware/script/vendor are opaque payloads (extract/import/passthrough)
FIT: kernel/ramdisk/fdt/script (script is an opaque element; config script link preserved)
U-Boot environment: NyaFsUboot plugin (first-class `load`/`store` + env load/save/list/get/set/unset/import/export/new/size/layout/redundant)
Raw MBR/GPT disk images (done: `DiskImagePlugin` + `DiskImageWriter`, primary + extended MBR + GPT)\nIceRiver `.bgz` (hidden `NyaFsIceRiver` plugin: AES-256-CBC + gzip/tar; read/write; direct `.bgz` extension or `load ... all bgz`; ICM168 3.2.15 / custom KS0 Pro/KS5L/KS5M keys unknown)\nDetectionCapabilities (`Magic`/`Extension`/`ExplicitFormat`) + `ImageData.SourceName` + forced `load ... all <format>`

## Encryption
FIT encryption (AES)

## Plugins
Plugin system
* Change all fs readers/writers to plugin-base system, provided by NyaPlugin class: Provide reader, provide writer
* Change all compressors as plugins
* Change all image formats as plugins
* Change all commands to plugin
Editing filesystem: change users/groups/rights (partial: FsIdentityDatabase, named chown/chgrp, user/group list/add/del)
Lua scripts as commands: open file, edit, save

Filesystem i/o
  [optional] Filesystem compression wrapper [cramfs, squashfs has internal compression, additional compression is not needed]
    [optional] Image


##  Additional images processing
Uboot (TVIP)
Secondary bootloader (Android)
Recovery DTB (Android)
Different resources (TVIP splash)

## Commands
User/Group id change for all system: from -> to


## Remote access
Access, adding and editing files from exist commanders like mc, WinSCP and other:
SCP
SFTP
FTP
NFS

TFTP: return different images based on requested filename

## Links
1. [filesystems info](https://gitlab.arm.com/linux-arm/linux-ae/-/tree/WIP-pmu-nmi/fs)
- Merged BMU writer: done (BmuMergeWriter, inner re-sign, offsets/sizes, whole-file CRC32 with zeroed CRC field).

## Legacy vendor containers
- ABV4 относится к Actions Semiconductor, не к Allwinner LiveSuit; отдельный формат, нужен образец.
- Allwinner LiveSuit / PhoenixSuit / zdisk: старые форматы без доступных образцов; не путать с PhoenixCard (PHOENIX_CARD_IMG) и WTY.

## Filesystem backlog (reviewed; samples/targets needed)
Rule: do not add a format without a real sample or a concrete device; detection-only
is acceptable when the magic/extension is clear.

Already covered / not a new format:
- DOS-FAT: supported as FAT12/16/32.
- SmartMedia DOS-FAT: FAT data area; raw SmartMedia needs SSFDC OOB/ECC mapping.
- FileX (Azure RTOS): FAT/exFAT-compatible; LevelX is a NAND wear-leveling layer,
  not a filesystem format.
- LogFS: removed from Linux 4.10 (2016), complex journal/inode-file design, no
  samples; defer.
- FLogFS (b.nahill): tiny append-only NAND logging FS for Cortex-M, no dirs,
  needs raw OOB dump; defer.

Open source/spec exists, read-only feasible (high effort unless noted):
- Btrfs: generateable/mountable in WSL, but reader scope is very large (CoW/checksums/trees); deferred.
- minix fs: done (dev, read-only) — v1/v2/v3, 14/30/60-char names, fixtures via mkfs.minix.
- ReiserFS: read-only, obsolete/complex; low priority.
- NTFS: done (dev, read-only) - MFT/FILE_NAME tree, resident/non-resident DATA runlists, mkntfs fixture.
- HFS (classic, Mac OS Standard): done (dev, read-only) - MDB, catalog B-tree, extents overflow, hfsutils fixture.
- CP/M 2.2/3: done (dev, external `NyaFsAncientFs` plugin) - read-only reader (8.3 names, user areas, 8/16-bit pointers, skew, extents) plus fresh `ibm-3740` repack writer; cpmtools fixtures.
- TRS-80 DMK (CP/M): done (dev, external `NyaFsAncientFs` plugin, read-only) - DMK IDAM extraction, 40T/18S/256B Model 4 CP/M geometry, skew 2; real `CPM QC.dmk` validated against cpmtools `trsg`.
- TRS-80 TRSDOS/LDOS (DMK): done (dev, external `NyaFsAncientFs` plugin, read-only) - track 20/17 directory, 32-byte entries, extent list, 3-sector granules; real `CHURCH DATA` sample0/sample1 validated. FXDE chains and date/protection metadata remain.
- Tandy CoCo Disk BASIC (`.dsk`): done (dev, external `NyaFsAncientFs` plugin, read-only) - track 17 directory, granule-map chains, 9-sector granules; real `Robert Rhythm` 35T image validated against `cocofs`.
- ImageDisk (`.imd`): done (dev, external `NyaFsAncientFs` plugin) - uniform tracks copied, mixed-sector tracks packed into the largest sector size and padded; real `DISKUTIL IMPORTANT.imd` loads through CoCo, `CPM.imd` mixed geometry parsed.
- WOZ Apple II 5.25" (`.woz`): done (dev, external `NyaFsAncientFs` plugin) - WOZ1/WOZ2, TMAP/TRKS, 6-and-2 GCR, ProDOS logical order; real ProDOS WOZ validated. DOS 3.3/13-sector remain.
- SCP Apple II flux (`.scp`): done (dev, external `NyaFsAncientFs` plugin) - SCP flux/TDH, zero gaps, PLL, 6-and-2 GCR, ProDOS order; validated with a clean Greaseweazle-generated SCP. Copy-protected/error SCPs remain unsupported.
- MFS (Macintosh File System): done (dev, external `NyaFsAncientFs` plugin, read-only) - MDB, packed 12-bit VABM, flat directory, data forks; synthetic 400 KiB fixture.
- Disk Copy 4.2 wrapper: done (dev, external `NyaFsAncientFs` plugin) - 84-byte header/tag unwrap; validated on real Finder 1.0 System Disk.image.
- StuffIt 1.x/3.x: done (dev, external `NyaFsAncientFs` plugin) - SIT!/rLau parser, method 0 and 13 LZ+Huffman; real System 1.1 archive validated.
- StuffIt remaining: static-table method 13, methods 1/2/3/5/8/14/15, StuffIt 5 (`SIT5`), encrypted entries, resource forks (both forks currently only data fork is exposed).
- Early Mac CD archives: `cd.html` is an article/history page with no direct CD downloads; the referenced 400K/800K disk archives are already covered through MFS/HFS + StuffIt/Disk Copy 4.2.
- UNIX V6 filesystem (PDP-11 RX50): done (dev, external `NyaFsAncientFs` plugin, read-only) - superblock, 32-byte inodes, 16-byte dirs, direct + ILARG files, device nodes; real `ra1boot.rx50` validated.
- Commodore DOS (`.d64`): done (dev, external `NyaFsAncientFs` plugin, read-only) - BAM, directory/file chains, PETSCII, 35-track; real C128/C64 images validated.
- Amiga OFS/FFS (`.adf`): done (dev, external `NyaFsAncientFs` plugin) - root hash, dirs/files, FFS block lists, OFS nextData chains; real ADFs validated; fresh 880K FFS repack writer (flat root, max 72 blocks/file).
- Atari DOS 2.x (`.atr`): done (dev, external `NyaFsAncientFs` plugin) - ATR header, sector 360 directory, contiguous files; real DOS 2.5 images validated; fresh 720x128 repack writer.
- Apple ProDOS 8 (`.po`): done (dev, external `NyaFsAncientFs` plugin) - volume/directory blocks, seedling/sapling/tree, subdirs; real AppleWorks images validated; fresh 140K flat-root repack writer.
- AXFS: compressed XIP read-only; project is dead; low priority.
- SquashFS 1.x/2.x/3.x and the LZMA `qshs`/`shsq` variants (DD-WRT/BCM47xx), plus big-endian 4.0 (`sqsh`): only 4.0 little-endian is read today. Real DD-WRT WR1043ND sample (3.1 BE, magic `qshs`) is available; a separate read-only 3.x reader is feasible but sizeable. Deferred.
- MnemoFS (NuttX): NAND log FS, paper/source; no samples.
- STORfs: MCU log FS, open source; no samples.
- Reliance Edge: commercial, source under license, no public on-disk spec.
- EFS: ambiguous (SGI EFS has docs; vendor "Embedded FS" is proprietary).

Vendor/closed, no public on-disk spec (skip unless a sample/NDA appears):
- Cypress FFS (source gated), EFTS (QNX), EdgeFS (Tuxera), TargetFFS-NAND,
  SafeFLASH (HCC), emFile (SEGGER), rl-flashfs (Keil), TrueFFS/NTFL (DiskOnChip).
- MNFS: research FS (mobile multimedia NAND, 2006), paper only.
## BANG catalog backlog (binaryanalysis-ng)

Reference: https://github.com/armijnhemel/binaryanalysis-ng
Parser tree: `src/bang/parsers/<category>/<format>/` (995 parsers; categories:
archivers, filesystem, firmware, executable, image, media, system, ...).
Each parser has `signatures`/`extensions`; many formats have a Kaitai `.ksy`
spec and test data under `test/testdata/unpackers/`.
Device/format notes: `doc/firmware-test-notes.md`.

License note: BANG is GPL-3.0. Reading the code/spec for understanding is fine,
but do not copy code into this project; implement independently from the on-disk
format facts (magics, offsets, checksums).

Use this list as a roadmap; formats are only added when there is a real sample
or a concrete device target. Priorities are ordered by sample availability and
expected payoff.

### Priority A - sample/spec already available

- [x] TP-Link/Mercusys/Mercury MiniFS (`fs.minifs`, read-only): DONE in public `NyaFsTpLinkMinifs` (v1/v2/v3); magic
  `MINIFS\0...`; versions 1/2/3. Our Archer C6 v4 sample is v3
  (`test/tplink/c6-firmware1.bin` @0x157000, or `chunk2_minifs.bin`):
  `version=3`, `num_files=362`, `largest_file=395008`, `name_table=5116`.
  BANG spec: `filesystem/tplink_minifs/tplink_minifs.ksy`; reference samples:
  RE450(V4) 210531, TL-WA850RE(EU) V7.0 250808; paper arXiv:2407.05064.
  LZMA blobs may contain several files (v3), paths/hashes in v2.
- [x] SEAMA container (`image.seama`) - DONE in public `NyaFsDLink` (multi-record, DIR-600 revB LZMA image); magic `5E A3 A4 17`; image + metadata;
  common on Netgear/D-Link NAND. Reference sample: DIR-600 revC1 firmware.
- [x] D-Link FPKG (`image.dlink-fpkg`) - DONE in public `NyaFsDLink` (DFL-TEST test.pkg); magic `FPKG`; files with names in the
  header. Complements existing wrgg/HDR0/cr6b support.
- [x] bFLT (uClinux executable, detection/extraction): DONE in public `NyaFsBflt`
  (`image.bflt`); magic `bFLT`; version 1-4, plain and gzip (flag 0x4),
  gzdata/XIP detected but not decoded; exposes text/data/relocations.
  Validated on Foscam FI8908W plain + gzip v4 executables.
- [x] CBFS (coreboot filesystem, read-only): DONE in public `NyaFsCbfs`
  (`fs.cbfs`); components `LARCHIVE` + master header `ORBC`; deleted/free-space
  entries (type 0xFFFFFFFF) skipped; component paths become directories.
  Validated on libreboot 20241206 x200_4mb SeaBIOS ROM (4 MiB, 26 components).
- [ ] YAFFS2 (NAND filesystem, read-only): no fixed magic; chunk headers
  `03 00 00 00 01 00 00 00 FF FF` (and variants). BANG has 38 test files.
- [x] AVB/vbmeta (`image.avb`): DONE in public `NyaFsAvb`; magic `AVB0`;
  header + hash/signature/public key, property/hash/hashtree/cmdline/chain
  descriptors; read-only metadata. Validated on a real Android 11 vbmeta.img.
- [x] Android OTA payload (`image.android-update`): DONE in public
  `NyaFsAndroid` as `image.android-ota`; magic `CrAU`; protobuf manifest,
  full-payload extraction and SHA-256 verification; delta operations needing
  the source are reported only. Validated on official AOSP sample payloads.
- [x] Android imgdata (`image.android-imgdata`): DONE in public `NyaFsAndroid`;
  magic `IMGDATA!`; header + 40-byte entries, RLE splash images exposed as
  PNG children; read-only. Validated on the Nexus 5 hhz20h imgdata partition.

### Image metadata (new plugin, read-only)

- [x] `image.image-info` (aliases `imageinfo`, `img-info`, `photo`, `exif`):
  DONE in public `NyaFsImageInfo`; header-only metadata for JPEG/PNG/GIF/BMP/
  TIFF/WebP/HEIF/AVIF; dimensions, color/compression, frames, EXIF (camera,
  orientation, exposure, GPS), ICC/XMP/text presence; no pixel decoding.
  Validated with small JPEG/GIF/PNG/BMP/TIFF/WebP/AVIF fixtures.

### Priority B - common vendor/SoC containers (sample needed)

- [x] Spreadtrum PAC (`.pac`) - DONE in public `NyaFsAndroid` (`image.spd-pac`): 0x84C header (packer/product/firmware
  versions, `FA FF FA FF` @0x844, entry count/offset), 0xA14 entries with UTF-16 id/name/version, size, flags, absolute
  data offset, load addresses; entries exposed as lazy children, truncated PACs still parse. Validated on a real
  `IQ436_SW_20140315_SW10_FLY.pac` (SC7710G, 21 entries) and a synthetic two-entry fixture; read-only.
- [x] MediaTek LK image (`image.mtk`): DONE in public `NyaFsAndroid`; magic
  `0x58881688`; 512-byte LK header (name/load address/mode) + payload,
  exposed as `lk.bin`; read-only. Synthetic header/payload tests.
- [x] Nokia/FIH NB0 (`.nb0`) - DONE in public `NyaFsAndroid` (`image.nb0`): u32 entry count + 64-byte entries
  (lo/hi offset+size, name[48]); no magic, selected by `.nb0` extension and validated by the last-entry-ends-at-EOF rule.
  Partitions exposed as lazy children. Spec: nb0-unpack `ksy/nb0.ksy` (CC0). Real header validated by range
  reading the 2 GB Nokia PLE-3320 ZIP: 47 contiguous entries ending exactly at 4 817 871 623 bytes (3 KB table
  kept as a fixture). Read-only.
- [x] Samsung/Android DHTB - DONE in public `NyaFsAndroid` (`image.dhtb`): 512-byte header (`DHTB`+v1, SHA-256 @8,
  payload size LE @0x30) + `ANDROID!` boot image at 0x200; SHA-256 verified, vendor trailer preserved/reported,
  payload exposed as `boot`. Validated on a real SM-T280 boot.img (14,065,684-byte payload, 660-byte trailer) and a
  synthetic fixture; read-only.
- [x] Qualcomm QCDT (`image.qcdt`): DONE in public `NyaFsAndroid`; magic
  `QCDT`; v1/v2/v3 tables, each entry exposes its FDT as `dtb0`/`dtb1`/...;
  platform/variant/subtype/SOC revision/PMIC metadata; read-only. Validated
  on a v1 synthetic sample built from a real DTB.
- [x] Rockchip RKBoot (`MiniLoaderAll`) - DONE in public `NyaFsRockchip` (`image.rkboot`): packed 0x66 header (`BOOT`/`LDR `,
  version/merge/date/chip, 471/472/loader entry groups, sign/rc4), 0x39 entries with UCS2 names, trailing rkdeveloptool
  CRC32 (poly 0x04C10DB7). Entries exposed as lazy children. Validated on a real RK3188 loader from the yk976 firmware
  (4 entries, CRC ok) and on the RKFW-embedded `MiniLoaderAll.bin`; RKFW plugin priority raised to 120 so the RKAF image is
  not mistaken for a raw flash dump. Read-only.
- [x] D-Link DIR-600M C1 web-UI firmware (`image.dlink-dir600m`): DONE in
  public `NyaFsAndroid`; `DIR600M` header + 28 LZMA-alone streams exposed as
  `stream00.bin`…`stream27.bin`; read-only. Real v3.08 image validated.
- [x] D-Link DWR-953/DWR-956/DIR-400 release image (`image.dlink-rtl`): DONE
  in public `NyaFsAndroid`; LZMA kernel + raw SquashFS rootfs (`hsqs`/`sqsh`),
  exposes `kernel.bin` and `rootfs`; `DetectBeforeCompression` keeps the
  trailing rootfs. Real DWR-956, DWR-953 and DIR-400 samples validated;
  read-only.
- [x] D-Link DWR-921 release image (`image.dlink-dwr921`): DONE in public
  `NyaFsAndroid`; uImage kernel + raw SquashFS rootfs, exposes `kernel` and
  `rootfs`; read-only. Real 4.0.2 sample validated.
- [x] Android/Qualcomm/LG bootloader (`BOOTLDR!`): DONE in public
  `NyaFsAndroid` as `image.bootldr`; header + 68-byte image table, exposes
  `sbl1`/`tz`/`rpm`/`aboot`/`sdi`/`imgdata`; nested `imgdata` and `tz`/`rpm`
  detection works. Validated on the Nexus 5 hhz20h bootloader.
- [ ] Huawei boot image: magic `3C D6 1A CE`.
- [x] Samsung TEEGRIS TZAR - DONE in public `NyaFsTeegris` (`fs.tzar`): 16-byte header (`7F A5 54 41` magic,
  flags, total size, file count) + `i32 name_len, i32 data_len, name+NUL, data` records; paths split into
  directories, files read-only. Header guess confirmed on a real `startup.tzar` from a Samsung Exynos9820 kernel
  tree (27 TEE libs/TAs, 5 044 890 B); export verified by SHA-256. Tests `TzarTests.cs`; read-only.
  Still open: `.fls` (Samsung legacy flash file) needs a sample.
- [x] BDL firmware package (`ibdl`) - DONE in public `NyaFsBdl` (`image.bdl`): 2345-byte header, `ipkg` packages,
  276-byte entries with package-relative offsets, files exposed as lazy children. Spec: `theubusu/unixtract`
  `src/formats/bdl`; synthetic fixtures only. Read-only.
- [x] Sercomm router firmware - DONE in public `NyaFsSercomm` (`image.sercomm`): 0xA0 header (type1/type2), derived AES-256-CBC
  key (MD5 chains + Sercomm hexdigest quirk + permutation table), gzip stage-2 records exposed as blocks. Validated by a
  Type 1 round-trip test; vendor image (Speedport W724V Type C / Entry 2 / Neo) still to be fetched for field validation. Read-only.
- [x] Luxul LXL firmware - DONE in public `NyaFsLuxul` (`image.lxl`): `LXL#` header v0-v3 (flags/board/release,
  blobs offset+len), payload exposed as `image`, `D#` certificate/signature blobs as children. Spec: OpenWrt
  `firmware-utils/src/lxlfw.c`; validated with synthetic v1/v3 fixtures. Read-only.
- [x] PX4 firmware - DONE in public `NyaFsPx4` (`image.px4`): `.px4` is a JSON manifest (`magic` `PX4FWv2`, board/version/git
  fields, `image`/`parameter_xml`/`airframe_xml` as base64+zlib), decoded fields exposed as `image`, `parameters.xml`,
  `airframe.xml`. Validated on `modalai_voxl2-io_default.px4` (PX4-Autopilot v1.18.0); read-only.

### Priority C - camera/IoT vendor formats (sample needed)

- [x] Reolink/Swann PAK - DONE in public `NyaFsPak` (`image.pak`): magic `13 59 72 32`
  (`0x32725913`), 32/64-bit header (magic, CRC32, type), then `name[32] version[24] start len`
  sections and 76-byte MTD parts; section count derived from the first section start.
  Sections exposed as lazy children (BCL1/uImage/SquashFS detected normally); CRC verified on
  the full image. Validated on Reolink D400 136_20121001 (5 068 155 B, 11 sections, CRC ok,
  rootfs 253 entries + Linux 4.1.0 kernel). Spec: `pakler` 0.2.0 (MIT). Read-only.
- [x] Anjvision/Anjoy - DONE in public `NyaFsAnjoy` (`image.anjoy`): `ANJOY888` +
  checksum + total size; info block (version 3, kernel offset/size, kernel CRC32,
  board model), uImage kernel + SquashFS rootfs. Real FCA30/MC300/MC500L samples;
  kernel CRC32 verified, outer checksum algorithm still unknown. `AnjoyTests.cs`.
- [x] INSTAR BNEG - DONE in public `NyaFsInstar` (`image.bneg`): 20-byte header
  (`BNEG`, major/minor 1.1, kernel/rootfs lengths), children `kernel`/`rootfs`.
  Real IN-2905 v2 sample: kernel = ZIP with `linux.bin` (bFLT), rootfs = big-endian
  ROMFS (115 entries). Spec: binaryanalysis-ng `instar_bneg.ksy` (MIT); tests
  `BnegTests.cs`; read-only. Newer `update.pkg` is also done: `archive.instar-pkg`
  restores permuted `PK\x03\x07`/`PK\x01\x08`/`PK\x05\x09` signatures, drops the 128-byte
  trailer and reuses the ZIP reader (real IN-8015 sample, 368 files, `InstarPkgTests`).
- [ ] Milbeaut (Fujitsu): magic `MILBEAUT`.
- [ ] Sunplus burn file: magic `SUNP BURN FILE\0\0`.
- [ ] Zcomax: magic `firm` (`66 69 72 6D`).
- [ ] GDFW: magic `GDFW`.
- [ ] LOD: magic `#$mode=flsh_spi32m`.
- [ ] AH00 / AIH0: magic `AH00` / `AIH0`.
- [ ] Ambarella container: magic `90 EB 24 A3` @0x818 (we already have
  Amba ROMFS and private Z-CAM/FiMi variants; this is the generic container).
- [ ] Linux x86 bzImage: `HdrS` @514 (if not already covered by the kernel
  readers).

### Filesystem backlog additions

- [ ] PFS (`PFS/0.9\0`, plus 40-byte entry variant).
- [x] Parrot PLF - DONE in public `NyaFsParrot` (`fs.plf`): `PLF!` header 56,
  20-byte entries, 0x09 filesystem elements (dirs/files/symlinks, gzip payloads),
  partitions exposed as `part_*`. Real Bebop 2 4.7.1 sample (1313 entries, 388
  symlinks); spec `InfectedPacket/vulture`; tests `PlfTests`.
- [ ] WDK 2.0 (`WDK 2.0\0` @18; LZMA inodes).
- [ ] D-Link ROMFS (`ROMFS v9` @16).
- [ ] DTO (`D7 B7 AB 1E`).
- [ ] SquashFS 1.x/2.x/3.x + LZMA `qshs`/`shsq` + BE `sqsh` (already tracked
  above; DD-WRT WR1043ND sample available).

### Archive/compressor coverage

We have: gzip, bzip2, xz, lzma, lzo, lz4, zstd, tar, zip, cpio.
Missing (BANG has parsers):
- [ ] 7z (general archive, not only the DJI nested case).
- [ ] cab, wim, xar, mozilla_mar, rpm, ar.
- [ ] lzip, lrzip, snappy, stone, zchunk, compress (.Z), lz4legacy.
- [ ] respack, ds_store, appledouble, android_backup.
Add on demand; several are easy magic+index parsers.

### Executable formats

- [ ] bFLT (priority A above).
- [ ] BTF, NAPP header, PEF, SWF, WebAssembly, xo65.
- [ ] DEX/VDEX (Android) and Java class files.
- [ ] LLVM IR wrapper.

### Other BANG categories

Images/media/fonts/documents/browser/system files are out of scope for firmware
containers unless a concrete device needs them.

### Useful BANG sample sources

- `test/testdata/unpackers/` (yaffs2, xar, lzip, snappy, srec, ihex, simg,
  squashfs, jffs2, ...).
- `doc/firmware-test-notes.md` (router/camera firmware -> formats, including
  SEAMA/D-Link, bFLT/Foscam, Amba/ROMFS, MemFS).
- MiniFS samples: RE450(V4) 210531, TL-WA850RE(EU) V7.0 250808.

## Old phones

- [x] Sony Ericsson BABE (`.mbn`/`.fbn`) - DONE in public `NyaFsSonyEricsson` (`image.babe`):
  header `BA BE`/`0xBEBA`, version 2-4, block table with load addresses; K750 samples
  (285/81/4 blocks), spec `farid1991/seftool` (GPL-2.0). Tests `BabeTests`.
  semcfs inside `.fbn` is not parsed yet (FAR PhoneFS = OBEX; SEFStool/main2raw closed).

## 2026-12-14: ext4 - remaining after 1.26.1 (practical value)

Done in 1.26: mke2fs default profile (flex_bg, sparse_super, resize_inode, orphan_file, dir_nlink/large_file/huge_file, signed hash) and htree dir_index (dx_root/dx_node/leaves, HALF_MD4, <=2 levels, read+write).

- [x] **Verify metadata_csum in the reader** (done 2026-12-23, NyaFs 1.35.2) - `Ext2FsReader` implements `IReadCompleteness` (`IsComplete`, `ChecksumErrors`/`ChecksumErrorCount`, full `VerifyMetadataChecksums()` scan); lazily verifies superblock, group descriptors, bitmaps (skipping `*_UNINIT`), inodes, dir/dx/extent/xattr blocks; `ExtChecksum` has the primitives. `NyaFsTests/ExtChecksumTests.cs` 14/14 (real mke2fs fixtures + corruption of every metadata kind). Checked against e2fsprogs `csum.c`; orphan-file blocks, backup superblocks and JBD2 replay were still not checked then (JBD2 replay added in 1.35.3).
- [x] **File holes / unwritten extents (sparse)** (NyaFs 1.45.0, 2026-12-24) - universal `FileRange` (`Hole`/`Unwritten`, `FilesystemEntry.FileRanges`/`Items.File.FileRanges`), `IFilesystemSparseBuilder` wired through `BaseFsReader`/`BaseFsWriter`; ext2/3/4 and XFS readers report Hole/Unwritten ranges and writers honor them (ext4 unwritten `ee_len > 32768`, XFS unwritten startoff bit 63; ext2/3 holes via zero block-map pointers, Unwritten degrades to Hole). Options `ext4/ext2/ext3/xfs.sparse-files`: `auto` (default) preserves source ranges, `true` generates holes for all-zero blocks only when the input has no sparse ranges, `false` writes dense; `inline_data` is bypassed for sparse files. Tests `NyaFsTests/SparseFilesTests.cs` 5/5 (ext4 auto/true/false/all-hole, ext2/ext3 holes, XFS real fixture + round-trip + policies); `e2fsck -fn` and `xfs_repair -n` clean on sparse/unwritten images. Limitations: ranges are block-granular (full blocks and a zero partial last block), no partial-block holes or `fallocate` unwritten generation; other filesystems still write dense.
- [ ] **ea_inode** (value: low-medium) - xattrs larger than one external block (rare big/many attributes); normal `security.selinux`/`user.*` already fit.
- [ ] **Random `s_hash_seed`, write TEA/legacy hashes** (value: low) - seed 0 and HALF_MD4 are valid and pass e2fsck/mount; only differs from mke2fs output.
- [ ] **large_dir / 3-level htree (>1.5M names)** (value: low) - unrealistic on <2 GiB images; currently rejected cleanly.
- [ ] **lost+found and 4-8 MiB journal like mke2fs** (value: cosmetic) - e2fsck/mount do not require them; only byte similarity to mkfs.
- [ ] **64-bit high halves** (value: low) - >16 TiB volumes; the streaming writer already handles >=2 GiB with high=0.
- [ ] **bigalloc, fscrypt, fsverity, casefold, project quotas** (value: low) - rare corporate/encrypted images; fscrypt also needs keys. Only if a real sample appears.

Priority if revisited: metadata_csum verification -> sparse/unwritten (separate plan) -> ea_inode; the rest as samples appear.

## 2026-12-20: Journal replay for dirty volumes — second priority

Journals/logs are currently read as-is; writers emit clean volumes. That covers normal firmware images, but live snapshots or crash-unmounted volumes (DIRTY, log_start != log_end, etc.) may have inconsistent metadata. Deferred to the second queue until real dirty samples appear.

- [x] **BFS (BeOS/Haiku)**: done 2026-12-24 (NyaFsBfs plugin) - `BfsJournalReplay` replays the dirty journal into an image copy: `flags=DIRT`/`log_start != log_end`, `run_array` entries (count/max_runs/runs), multiple entries and runs, log ring wrap, superblock-target validation; `BfsReader` exposes `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; errors fall back to the committed tree with `IsComplete=false`. Writer still emits a clean journal. Spec-shaped dirty fixture `bfs-log-dirty.img.gz`, generator `make_bfs_dirty_fixture.py`, `BfsJournalTests` 4/4; Haiku `bfs_shell` replays the same fixture and `checkfs -c` is clean.
- [x] **ext2/3/4 (JBD2)**: done 2026-12-23 (NyaFs 1.35.3) - replay into an in-memory `BlockOverlayStore` before the superblock is opened; the source file is never modified. `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; internal journal inode 8, V1/V2, legacy no-checksum and CSUM_V3 (+64bit), tags with UUID/SAME_UUID, escaped data blocks, revoke blocks, uncommitted tail ignored, CRC32C descriptor/tag/commit/superblock; failures set `IsComplete=false` and keep the original store. `ExtJournalTests` 7/7. Unsupported: CSUM_V2, fast commits, external journal; backup superblock not used.
- [x] **NTFS**: done 2026-12-24 (NyaFs 1.37.0) - `NtfsLogReplay` reads `$LogFile` via MFT record 2/runlist, parses v1.1 restart pages (RSTR + MST update sequence), dirty state (client_in_use_list/flags), RCRD pages and `LOG_RECORD`s, and applies committed redo actions to an image copy (`UpdateResidentValue`, `UpdateNonResidentValue` raw clusters, `SetNewAttributeSizes`, non-resizing `UpdateMappingPairs`, bitmap set/clear; MFT records via USA protect/deprotect). `NtfsReader` exposes `LogPresent/LogDirty/LogReplayed/LogReplayedActions/LogError` + `IsComplete`; errors fall back to the committed tree with `IsComplete=false`. Fixtures `ntfs-log-base.img.gz` / `ntfs-log-dirty.img.gz`, generator `make_ntfs_log_dirty_fixture.py`, `NtfsLogTests` 4/4 (NTFS group 38/38); `ntfsrecover` oracle replays the same fixture. Unsupported: log v2.0/fast-restart, multi-page records, undo, index-entry/attribute structural actions; writer emits a clean 0xFF `$LogFile`.
- [x] **XFS**: done 2026-12-24 (NyaFs 1.36.0) - `XfsLogReplay` replays the internal log into an image copy: v2 log records, active chain by LSN/tail, unpacked cycle data, redo items `INODE` (core, bigtime/nrext64, DATA/EXT/ADATA/AEXT/DEV) and `BUF` (128-byte dirty map, inode-buffer `di_next_unlinked`, cancel table); a clean unmount record needs no replay. `XfsReader` implements `IReadCompleteness` + `LogPresent/LogDirty/LogReplayed/LogReplayedItems/LogError`; errors fall back to the committed tree with `IsComplete=false`. Real dirty fixture `xfs-log-dirty.img.gz` (320 MiB), generator `make_xfs_logtree_fixture.py`, `XfsLogTests` 4/4. Writer still emits a clean mkfs-style unmount record. Unsupported: continued ops/transactions spanning records, DBROOT/ABROOT, intent/done items, EFI/EFD/IUNLINK/ICREATE/DQUOT/quota/XMI/XMD, external logs, non-LE log format; log record CRCs and on-disk LSN skip rules are not verified.
- [x] **Btrfs**: done 2026-12-24 (NyaFsBtrfs plugin) - reader replays the `log_root` tree log in memory: inode items, DIR_LOG_INDEX/ITEM ranges, DIR_INDEX/ITEM entries, extent items (overlap/truncate), xattr items; properties `LogTreePresent/LogTreeReplayed/LogTreeReplayedItems/LogTreeError`, malformed log falls back to the committed tree with `IsComplete=false`. Real dirty snapshot `btrfs-logtree-dirty.img.gz`; `BtrfsLogTests` 4/4. Writer still emits a clean snapshot. Not replayed: orphan cleanup, xattr deletions absent from the log, quota/relocation, snapshot history.
- [x] **F2FS**: done 2026-12-24 (NyaFs 1.40.0) - `F2fsRollForwardReplay` scans the dirty-checkpoint (`CP_UMOUNT_FLAG` clear) warm-node fsync chain from `cur_node_segno/blkoff`, checks node footer `cp_ver` (plain/CRC/NOCRC), overlays NAT for `FSYNC_BIT` nodes and merges dentry-marked inode names (`i_pino/i_name`) into `ReadDir`; chain loop/error sets `RollForwardError`, `IsComplete=false` and falls back to the committed checkpoint tree. `F2fsFsReader` implements `IReadCompleteness` + `RollForwardPresent/Dirty/Replayed/ReplayedNodes/Error`; `F2fsCheckpoint` parses curseg fields/checksum. Fixtures base/dirty + generator `make_f2fs_rollforward_fixture.py`, `F2fsRollForwardTests` 4/4 (F2FS filter 17/17). Oracle `fsck.f2fs -f -d 1` records both fsync inodes/data and reports checks OK. Unsupported: warm-node chain only, read-only overlay, strict UTF-8 dentry add/replace, no rename-delete/orphan/quota/zoned; writer emits a clean checkpoint.
- [x] **JFS/JFS2**: done 2026-12-24 (NyaFs 1.39.0) - `JfsJournalReplay` replays the inline log into an image copy: `s_logpxd`, log superblock (`LOGREDONE`/`LOGMOUNT`), log page header/trailer + `findEndOfLog`, backwards `lrd` record walk to `LOG_SYNCPT`, commit filtering (`LOG_COMMIT`/`backchain==0`), `LOG_REDOPAGE` after-image segments (`LOG_INODE`/`LOG_DTREE`/`LOG_XTREE`/`LOG_BTROOT`/`LOG_DATA`), newest-first byte dedupe, `LOG_NOREDOPAGE`/`LOG_NOREDOINOEXT` filters; `LOG_UPDATEMAP` is ignored. `JfsReader` implements `IReadCompleteness`/`IsComplete` + `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; errors fall back to the committed tree. Fixtures base/dirty + generator `make_jfs_journal_fixture.py`, `JfsJournalTests` 4/4. Oracle `jfs_fsck --replay_journal_only` (fixed jfsutils 1.1.15 source: distro package has an `afterdata` symbol collision). Unsupported: inline log only, external journal/allocation-map side effects (UPDATEMAP/IAG/dmap) not applied; writer emits a clean log.
- [x] **ReiserFS 3.6**: done 2026-12-24 (NyaFs 1.42.0) - `ReiserfsJournalReplay` replays the internal standard journal (8192 data blocks at block 18 + header at block 8210): journal header fast path and full scan (descriptor `ReIsErLB` magic, matching commit at `(offset+len+1)%size`, transaction/mount ids, trans_max), desc/commit target list with wrap, volume/reserved-area checks, copy-on-write replay image, superblock re-read; `ReiserfsReader` exposes `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError` (+ `IsComplete`), errors fall back to the committed tree. Fixtures base/dirty + generator `make_reiserfs_journal_fixture.py`, `ReiserfsJournalTests` 4/4 (ReiserFS filter 30/30). Oracle `reiserfsck --check -y -f`: 2 transactions replayed, No corruptions found. Unsupported: external journal device, 3.5 fixtures, no checkpoint/writeback of the replayed journal; writer emits a clean journal.
- [x] **OCFS2**: done 2026-12-24 (NyaFs 1.41.0) - `Jbd2JournalReplay.ReplayExternal` + `BlockOverlayStore.CopyPatchedTo` provide generic JBD2 replay; `Ocfs2Reader` finds `journal:*` system files, maps the journal inode through its extent list, treats a clean `s_start=1` with empty block 1 as clean, and applies committed JBD2 blocks to an image copy; errors set `JournalError`/`IsComplete=false` and fall back. `Ocfs2Reader` exposes `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`. Fixtures base/dirty + generator `make_ocfs2_journal_fixture.py`, `Ocfs2JournalTests` 4/4 (OCFS2 filter 29/29). Oracle `fsck.ocfs2 -fFy`: Replaying slot 0's journal, hello `OCFS2 REPLAYED!!`, other unchanged, All passes succeeded. Unsupported: orphan cleanup/slot-map/quota/journal reset; writer emits a clean journal.
- [x] **GFS2**: done 2026-12-24 (NyaFs 1.43.0) - `Gfs2JournalReplay` + `Gfs2Reader`: maps `journal0` through `jindex` and its pointer tree, finds the newest valid log header (`gfs2_find_jhead`: binary search + forward scan, `lh_hash`/`lh_crc`/`lh_blkno` validation, clean on `GFS2_LOG_HEAD_UNMOUNT`), and scans the active region `[lh_tail, lh_blkno)` twice: pass 0 collects revoke descriptors/`LB` blocks (newest wins, wrap rule), pass 1 replays metadata descriptors (magic-checked) and JDATA entries (restoring `GFS2_MAGIC` when escaped); log headers inside the region are validated and skipped. Replay uses an image copy (caller buffer unchanged). `Gfs2Reader` exposes `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError` (+ `IsComplete`); errors fall back to the committed image with `IsComplete=false`. Writer fixed: `lh_crc` is now computed after `lh_addr`/`lh_jinode` are written. Fixtures `gfs2-journal-base.img.gz` / `gfs2-journal-dirty.img.gz`, generator `make_gfs2_journal_fixture.py`, `Gfs2JournalTests` 4/4 (GFS2 filter 26/26). Oracle `fsck.gfs2`: `-n` reports the dirty journal, `-y` replays `2 of 2 journaled data blocks` and `1 of 2 metadata blocks`, then all passes are clean. Unsupported: single `journal0` only, statfs updates and journal cleaning/writeback are not applied; writer emits a clean journal.
- [x] **HFS+**: done 2026-12-24 (NyaFs 1.38.0) - `HfsPlusJournalReplay` replays the in-FS journal into an image copy: volume header Journaled bit/journalInfoBlock -> JIB (BE flags/offset/size, NeedInit/external), `JNLx`/`JHDR` header (BE/LE, checksum, start/end/size/blhdr_size/jhdr_size), circular `block_list_header` chunks (checksum, block_info, CHECK_CHECKSUMS, killed blocks, wrap, coalesce by target offset=bnum*bsize). `HfsPlusReader`: `IReadCompleteness`/`IsComplete` + `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; errors fall back to the committed tree. Fixtures base/dirty + generator `make_hfsplus_journal_fixture.py`, `HfsPlusJournalTests` 4/4 (HFS+ group 28/28). Unsupported: external journal, old JHDR, relocation/history; writer emits no journal.
- [x] **UBIFS**: done 2026-12-24 (NyaFs 1.44.0) - `UbifsJournalReplay` + `UbifsReader` (`IReadCompleteness`/`IsComplete`, `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`): dirty master (`UBIFS_MST_DIRTY`), log-ring scan from `master.log_lnum` (CS with `cmt_no` check, REF nodes to buds validating `jhead/lnum/offs` and duplicates, stop on empty LEB/older sqnum), each bud LEB scanned from `bud.offs` (magic/len/CRC/pad), replay entries `INO` (nlink 0 = delete, O_TMPFILE re-link), `DATA`, `DENT`/`XENT` (target inum 0 = delete, parent+name match), `TRUN` (range-remove data blocks), sorted by `sqnum` and applied to the in-memory tree; errors set `JournalError`, keep the committed tree with `IsComplete=false`, caller buffer unchanged. Fixtures `ubifs-journal-base.img.gz` (19 LEBs, 3 files) / `ubifs-journal-dirty.img.gz` (update/add/delete/truncate, 2 bud LEBs), generator `make_ubifs_journal_fixture.py`, `UbifsJournalTests` 4/4 (UBIFS filter 16/16). Oracle note: the WSL kernel has no `ubifs`/`ubi` modules and `fsck.ubifs` needs `/dev/ubi`, so no kernel/fsck oracle was run; semantics were checked against `fs/ubifs/{replay.c,log.c,scan.c,recovery.c,tnc.c}`. Limitations: read-only overlay without master/log/LPT/lprops/orphan/size-recovery writeback; strict scan without torn-tail recovery; AUTH/HMAC not verified; mismatched master-copy recovery not implemented.

General approach: prefer applying committed records to an in-memory copy/overlay (don't modify the file), report `journal=dirty / not replayed` and `IsComplete=false` when replay is missing or fails; for `store` either reject dirty volumes explicitly or replay before building. Tests: synthetic dirty images with one transaction + fixtures, oracles (`e2fsck -p`, `ntfsfix`, `xfs_repair`, `bfs_shell checkfs`, etc.).

## 2026-12-21: Deleted-file recovery for QNX EFS/ETFS — DONE (2026-12-24)

The `fs.qnxefs` and `fs.qnxetfs` readers have an opt-in recovery mode (`new QnxEfsReader(data, null, RecoverDeleted: true)` / `new QnxEtfsReader(data, null, RecoverDeleted: true)`) that exposes recovered regular files under `/lost+found` and leaves the default live tree unchanged.

- [x] **QNX EFS (F3S)**: implemented in `Plugins/NyaFsAncientFs/QnxEfsReader.cs` (`RecoverDeleted`, `RecoveryIncomplete`, `RecoveredFileCount`). Ports the `qnxprobe` `recover_deleted()` scan: all `ALLOC`/`DELETE` extents not used by the live tree, supersede/next history chains, newest directory entry selection (`NO_SUPER`, mtime, unit/extent), chain validation against free/live/wrong-type/overlapping extents, leftover deleted/superseded extent attribution by live/deleted directory chains, and `/lost+found` categories `deleted/`, `unrecoverable/`, `old/`, `unnamed/` (parent paths preserved, names sanitized, `~N` collision suffixes). Unresolvable chains become empty `unrecoverable/` entries and set `RecoveryIncomplete`. Synthetic LE/BE fixtures recover all six `qnxprobe`/`efs.known.json` candidates with matching SHA-256; real `efs-qnx.img.gz` recovers `deleted/this_file_is_removed` (16 B, equal to live `this_file_is_a_copy`) and `old/this_file_is_large` (10240 B superseded extent).
- [x] **QNX ETFS**: implemented in `Plugins/NyaFsAncientFs/QnxEtfsReader.cs` (same properties). Active transaction pages are replayed in `(sequence, physical page)` order with page history; historical `.filetable` snapshots detect regular-file slots (`fid >= 6`) that disappear or get `pfid == 0xFFFF`, parent path is taken from the previous snapshot, and content is rebuilt from pages present before deletion. Complete files go to `/lost+found/deleted/...`; missing/reused clusters are filled with `0xFF`, placed under `/lost+found/incomplete/...` and set `RecoveryIncomplete`. Historical renames on the same fid are not deletions. Real `etfs-test_image.bin.gz` recovers deleted `this_file_is_removed` from the historical fid 8 page; invalidating that page's transaction record yields `incomplete/this_file_is_removed` while the live tree stays intact.
- [x] Tests: `NyaFsTests/QnxRecoveryTests.cs` 5/5 (EFS synthetic LE/BE, real QNX EFS recovery, real ETFS removed file, ETFS incomplete history) plus existing `QnxFlashFsTests` 15/15; default readers (`RecoverDeleted = false`) expose no `/lost+found` and keep the live tree unchanged. Docs `docs/qnxefs.md` and `docs/qnxetfs.md` updated. Recovery is read-only and regular-file-only.

## 2026-12-24: SpartaDOS / BW-DOS (.atr) — stage 1 reader DONE

- [x] Read-only SpartaDosReader + s.spartados plugin (aliases spartados/sparta-dos/bwdos/bw-dos/atari-spartados, Stage 1): ATR 128/256/512-byte sectors, boot sector version 0x11/0x20/0x21, root map, bitmap, sector-map chains with sparse sector 0, 23-byte directory entries (deleted skip, subdirectories, locked→0444, timestamps), multi-map files, nested directories, case-insensitive lookup, IsComplete/IDirectoryIdentity, VolumeName/Version/TotalSectors/FreeSectors/RootMap/IsFreeSector. Synthetic fixture spartados-test.atr.gz + generator make_spartados_fixture.py; NyaFsTests/SpartaDosTests.cs 4/4; docs docs/spartados.md.
- [ ] Stage 2 (TODO): writer + real SDX/toolkit ATR fixtures and external checker.
