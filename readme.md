# NyaImageTool

There is a tool for editing and converting uboot images in different formats: cpio, gz, legacy, FIT etc.
There is possible to add or update files in ramfs image.

## What's new in 1.5.0

Cross-platform **Avalonia GUI** (`NyaImageTool.Gui`) backed by a UI-independent
workspace/action layer (`NyaImageTool.Ui.Core`): automatic or forced image
detection, typed content tree, raw export/replace/drop of nodes, kernel inspector,
Device Tree editor with dtc-style values and overlays, two-panel filesystem editor
with drag-and-drop and FAR/Total Commander shortcuts, file properties (12-bit
permissions including SUID/SGID/Sticky, uid/gid, UTC timestamps, xattrs — limited
to what the active filesystem writer can preserve), and SFTP/NFS/TFTP services for
the loaded image. The release also includes disk layout/virtual disk work
(NyaFs 1.28–1.34), router/camera/dashcam/e-reader/wearable plugins, QCOW2/VHDX
writers and many format fixes. See [docs/release-1.5.0.md](docs/release-1.5.0.md)
and [docs/gui.md](docs/gui.md).

## What's new in 1.4.0

Major filesystem release (`NyaFs` 1.27.0): hardlink identity across all main
filesystems (ext2/3/4, XFS, UFS1/2, ReiserFS, GFS2, OCFS2, JFS, Btrfs, NTFS,
APFS, HFS+), modern ext4 (256-byte inodes, `metadata_csum`, `64bit`,
`inline_data`, mke2fs default profile, htree `dir_index`), full XFS extended
attributes (leaf/node/remote) and sparse inodes, NTFS symlinks/reparse and
LZNT1 compressed file reading, plus new filesystem readers/writers (NTFS, XFS,
Btrfs, HFS+/HFSX, APFS, OCFS2, GFS2, UFS1/2, ReiserFS 3.6, JFS, retro and
educational filesystems). See [docs/release-1.4.0.md](docs/release-1.4.0.md).

## What's new in 1.3.1

Packages: `pkg meta` for editing `depends`/`conflicts`/`provides`/custom metadata,
`provides`-aware dependency resolution in `pkg adddir`, full `pkg info` output,
and updated package documentation (createdir/adddir, gzip/zstd, version specs).
See [docs/release-1.3.1.md](docs/release-1.3.1.md).

## What's new in 1.3.0

Streaming image writers: every built-in filesystem can now emit its image
directly to a `Stream` (`IFilesystemStreamBuilder`), including UBIFS
(`PrepareLayout` + `PebStore`), multi-volume UBI, and nested `ubi`/`disk`
containers placed into NAND/disk slots. Large rootfs builds no longer allocate
the whole image in memory. See [docs/release-1.3.0.md](docs/release-1.3.0.md)
and [docs/build_plan.md](docs/build_plan.md).

## What's new in 1.1.0

Declarative layout/build plans (`build`, `mkimage`, `layout export|validate`) for
NAND, disk MBR/GPT, standalone filesystems, multi-volume UBI and El Torito ISOs;
RKFW/SWUpdate template layouts; `content.compression`; filesystem `size`/`fs-size`.
See [docs/release-1.1.0.md](docs/release-1.1.0.md) and
[docs/build_plan.md](docs/build_plan.md).

## Install / build

See [docs/BUILDING.md](docs/BUILDING.md) for Windows and Ubuntu instructions:
.NET 10 SDK, local NuGet feed (`NyaFs`, `NyaXZ`), build, tests, run and publish.

Manual/live testing checklist: [docs/manual-testing.md](docs/manual-testing.md).

![Run on linux](/docs/images/linux.png)

## Supported image formats
1. Kernel: compressed raw, bare arm64/riscv Image, zImage, fit, android, raw, legacy (kernel/kernel_noload)
2. Ramfs: cpio, ext2, squashfs, cramfs, romfs, compressed cpio or ext2, legacy (ramdisk/filesystem), fit, android image
3. Device tree: dtb, fit, legacy (flat_dt)
4. Other legacy uImage types (standalone, firmware, script, vendor boot images) are exposed as opaque payloads (inspect/extract/import).
5. Vendor: TVIP firmware (`TVIP`; kernel/rootfs/splash/uboot sections, `load ... all tvip` / `store ... all tvip`).
6. Android vendor_boot (`VNDRBOOT` v3/v4: vendor ramdisk fragments, DTB, bootconfig; `all vendorboot`).
7. Vendor: Philips Titan OS TV packages (`TIMG` classic and `TIMGPKGVER40`, `NFSB` dm-verity wrapper; components and the inner SquashFS are exposed, read-only).
8. Vendor: Fullhan HUFH recovery ROM (`<product>_recovery.rom`; header + partition table, exposes the raw uboot/kernel/appfs copies, read-only).
9. Vendor: Sony camera firmware (`FirmwareData_*.dat`: DAT/FDAT with CXD90014 double-AES, exposes `firmware.tar` + cramfs `updater.img`; TPZL partition images are decompressed, read-only).
10. Android: sparse images (`image.sparse`, expands chunks to `disk.img`) and dynamic-partition `super.img` (`image.super`, LP metadata v10.0–10.2, exposes `system_a`/`vendor_a`/...; read-only).
11. Vendor: Amlogic burn images (`image.amlogic-burn`: USB Burning Tool/`aml_sdc_burn` items, boot/rootfs sparse) and `AML_RES!` resource images (`image.amlogic-res`).
12. Vendor: SJCAM/Allwinner eGON `full_img.fex` (`image.egon`: boot0 + Android boot + SquashFS/JFFS2/JPEG) and Novatek BCL1 camera firmware (`image.bcl1`: Mona LZ decompression).
13. Vendor: TP-Link classic v1/v2/v3 firmware header (`image.tplink-fw`: bootloader + kernel + rootfs; stock and OpenWrt factory images).
14. Vendor: raw SPI-NOR flash dumps (`image.flash`: `mtdparts` or a heuristic partition map; IPC cameras and Broadcom/Realtek router dumps, read/write slot-preserving).
15. Vendor: TP-Link/EcoNet EN75xx DSL/GPON firmware (`image.tplink-en75xx`: `03 00 00 03`, two LZMA streams + SquashFS rootfs).
16. Vendor: old TP-Link VxWorks firmware (`image.tplink-vxworks`: header + zlib application + MemFS) and the read-only VxWorks MemFS filesystem (`fs.memfs`, `OWOW...`).
17. Vendor: Linksys WRT54G/GS v5-v6 VxWorks images (`image.linksys-vxworks`: 0x200 header, file descriptors, endian-neutral checksum; "VxWorks Killer"/prep images).
18. Vendor: TP-Link/Mercusys/Mercury MiniFS (`fs.minifs`: v1/v2/v3, LZMA blobs; Archer C6 v4, RE450, TL-WA850RE).
19. Vendor: D-Link firmware (`image.dlink`: wrgg/wrgn/HDR0/cr6b/uImage, `image.seama`: multi-record SEAMA, `image.dlink-fpkg`: FPKG archives; read-only).
20. Executable/ROM: uClinux bFLT (`image.bflt`: plain and gzip, text/data/relocations; read-only) and coreboot CBFS (`fs.cbfs`: `LARCHIVE` components and `ORBC` master header; read-only).
21. Android Verified Boot 2.0 vbmeta (`image.avb`: header, hash/signature/public key, property/hash/hashtree/cmdline/chain descriptors; read-only).
22. Android A/B OTA payload (`image.android-ota`: `CrAU` manifest, full-payload `REPLACE`/`REPLACE_BZ`/`REPLACE_XZ`/`ZERO`/`MOVE` extraction with SHA-256 checks; delta partitions requiring the source are reported only).
23. Qualcomm/LG bootloader imgdata (`image.android-imgdata`: `IMGDATA!` splash container, lists images and exposes them as PNG; Nexus 5 / LG, read-only).
24. Qualcomm/LG `BOOTLDR!` bootloader container (`image.bootldr`: Nexus 5/LG image table with `sbl1`/`tz`/`rpm`/`aboot`/`sdi`/`imgdata`; read-only).
25. Image metadata (`image.image-info`: JPEG/PNG/GIF/BMP/TIFF/WebP/HEIF/AVIF headers, dimensions, EXIF/ICC/XMP; no pixel decoding).
26. Qualcomm QCDT device-tree tables (`image.qcdt`: v1/v2/v3 entries, FDT children, platform/variant/PMIC metadata; read-only).
27. MediaTek LK image (`image.mtk`: 0x58881688 header, name/load address/mode, `lk.bin` payload; read-only).
28. D-Link DIR-600M C1 web-UI firmware (`image.dlink-dir600m`: `DIR600M` header + 28 LZMA streams, `stream00.bin`…; read-only).
29. D-Link DWR-953/DWR-956/DIR-400 release image (`image.dlink-rtl`: LZMA kernel + raw SquashFS rootfs, `kernel.bin`/`rootfs`; read-only).
30. D-Link DWR-921 release image (`image.dlink-dwr921`: uImage kernel + raw SquashFS rootfs, `kernel`/`rootfs`; read-only).
31. D-Link DLK6 section container (`image.dlink-dlk`: DIR-140L/506L/510L/640L, early DWR-921; `rootfs`/`kernel`/`squashfs` sections, kernel stays opaque; read-only).
32. D-Link `encrpted_img` (DIR-X series, fixed AES-256-CBC, decrypted UBI as `ubi`; read-only).
33. D-Link `encimg` (DIR-822/842, DIR-850L A1/B1, DAP-1665/2610, DIR-2610; key from image signature + seed, `firmware`; read-only).
34. D-Link/BDCOM `BDCO` (DI-1750/2630/3660; big-endian header with `1.3.1S` version tag, payload exposed as `payload`, codec still unknown; read-only).
35. Spreadtrum/Unisoc PAC (`.pac`, `image.spd-pac`: product/firmware version, 0xA14 entries exposed as lazy children; read-only).
36. Samsung DHTB boot container (`image.dhtb`: SHA-256 header + `ANDROID!` payload as `boot`; read-only).
37. PX4 firmware manifest (`image.px4`: JSON with base64+zlib `image`/`parameters.xml`/`airframe.xml`; read-only).
38. Sercomm router firmware (`image.sercomm`: 0xA0 header, derived AES-256-CBC stage 2, gzip record blocks; read-only).
39. Rockchip RKBoot/MiniLoaderAll (`image.rkboot`: BOOT/LDR header, entries as lazy children, rkdeveloptool CRC32; read-only).
40. Luxul LXL firmware (`image.lxl`: LXL# header, payload as `image`, D# certificate/signature blobs; read-only).
41. BDL firmware package (`image.bdl`: `ibdl` container, `ipkg` packages, files as lazy children; read-only).
42. Nokia/FIH `.nb0` firmware (`image.nb0`: entry table, partitions as lazy children; read-only).
43. Reolink/Swann `.pak` firmware (`image.pak`: 32/64-bit section table + MTD parts, sections as lazy children, CRC32; read-only).
44. INSTAR BNEG firmware (`image.bneg`: 20-byte header, `kernel` + `rootfs` as lazy children) and
    `update.pkg` (`archive.instar-pkg`: ZIP with permuted `PK\x03\x07`/`PK\x01\x08`/`PK\x05\x09` signatures + trailer; read-only).
45. Anjvision/Anjoy firmware (`image.anjoy`: `ANJOY888` header, uImage kernel + SquashFS rootfs as lazy children, kernel CRC32 verified; read-only).
46. Parrot PLF firmware (`fs.plf`: `PLF!` entries as a read-only filesystem, partitions as `part_*` files).
47. Sony Ericsson BABE firmware (`image.babe`: `.mbn`/`.fbn` blocks as `blk_<address>`; read-only).
48. TP-Link safeloader factory images (`image.tplink-safeloader`: MD5 preamble, 0x1000 vendor block, `fwup-ptn` text table, `os-image`→`kernel`, `file-system`→`rootfs`; `soft-version`/`support-list` decoded; read-only).
49. Buffalo router firmware (`image.buffalo`: 0xA0 tag + `start`/`asar1` encrypted blob, published `Buffalo` key, checksum verified; uImage+SquashFS split; read-only).
50. DrayTek DrayBoot firmware (`image.draytek-drayboot`: BE total length, `rDkmfaaryTedecz` signature, word-sum checksum, payload/uImage+rootfs; read-only).
51. Netgear/Sercomm `sErCoMm` ZIP factory images (`image.sercomm-netgear`: 512-byte header + checksum + ZIP + inner raw uImage/SquashFS; read-only).
52. D-Link HONEYBEE images in `image.dlink` (`HONEYBEE-FIRMWARE-...` header + uImage/SquashFS, `de ad c0 de` trailer) and SEAMA kernel+rootfs splitting in `image.seama`; read-only.
53. Generic uImage + trailing SquashFS (`image.uimage-rootfs`, low-priority fallback; exposes `kernel`/`rootfs`; OpenWrt D-Link DIR-825 C1 and raw uImage+SquashFS images). See `docs/router-firmware.md`.
54. Netgear router firmware (`image.netgear`: CHK `*#$^` header + kernel/rootfs, text `IMG` header + rootfs/uImage; read-only). See `docs/router-firmware.md`.
55. Tenda router firmware (`image.tenda`: uImage+TRX AC15, Realtek `cr6c`/`cs6c` kernel+SquashFS AC10, Tenda trx2 uImage wrapper; read-only; AC10 stock custom-XZ rootfs limitation).
56. Totolink `.web` firmware (`image.totolink`: `USERDATABIN`/`COMPDS` wrapper + Realtek `cr6c`/`cs6c` kernel + SquashFS rootfs + config trailer; read-only).
57. AVM FRITZ!Box uimg (`image.avm-uimg`: `VER3` 252-byte header, header/data CRC32, up to 20 named partitions as lazy children; read-only; official `.image` is TAR containing `./var/firmware-update.uimg`).
58. D-Link legacy opaque images (`image.dlink-legacy`: Ubicom `fa32 0080`, `D-Link_W/D/T`, old `bb 59/d9 ef f9`/`DLA50`/`MfbeGmz`/`MTS0` signatures, ARJ `NML.ARJ`/`NML.MEM`; payload extracted verbatim). BDCOM `BDCO` (`image.bdco`) container and version tags parsed; vendor payload codec still unresolved (`Plugins/NyaFsDLink/BDCO.md`).

## Supported filesystems
Supported at now:
1. CPIO ASCII (RW)
2. TAR (RW, GNU long names, PAX xattrs)
3. EXT2 / EXT3 / EXT4 (RW; xattr: external block + inline/EA-inode read)
4. SquashFs (RW; extended inodes + xattr table; read-only Allwinner/Tina shuffled-superblock variant via the `NyaFsAllwinner` plugin)
5. CramFs (RW; little-/big-endian detection, selectable output endian, 16-byte-inode TVIP variant)
6. RomFs (RW)
7. FAT12 / FAT16 / FAT32 (RW, VFAT long names)
8. F2FS (RW): files/dirs/symlinks, indirect/double-indirect, xattr (inline + external
   node) and per-file compression (ZSTD/LZ4/LZO/LZORLE, configurable cluster size).
9. UBIFS (RW): writer with LZO/Zlib/Zstd data compression, big LPT/LSAVE, xattr
   (XENT + hidden xattr inodes).
10. LittleFS / SPIFFS (RW, plugins).
11. ISO9660 (RW; Rock Ridge metadata, Joliet read fallback).
12. exFAT (RW; files/directories, UTF-16 names, allocation bitmap and up-case table).
13. EROFS (RW; LZ4 compact 4B/2B, big pcluster, ztailpacking, whole-file/tail fragments, inline/shared/long-prefix xattrs).
14. UDF (RW basic; ECMA-167/OSTA, ICB FE/EFE, directories, files, symlinks, VAT/sparable read/write).
15. YAFFS2 (RW basic; raw NAND page/OOB auto-detection, files, dirs, symlinks, special files).
16. JFFS2 (RW basic; raw MTD, little/big endian, zlib/rtime/lzo, cleanmarkers, xattrs).
17. YAFFS v1 (RW; classic 512+16 OOB tags, SmartMedia ECC, serial duplicate resolution).
18. JFFS v1 (RW; Axis 60-byte raw inodes, LE/BE, eraseblock padding).
19. XFS v4/v5 (RW; v5 CRC writer, shortform/block/leaf/node dirs incl. >167 entries, inline/bmbt extents, symlinks, devices, fifo/socket, shortform xattrs).
20. Minix v1/v2/v3 (RW; 14/30/60-char names, indirect blocks, symlinks/devices).
21. NTFS (RW; fresh 3.1 volume, MFT, resident/non-resident DATA, B+tree indexes).
22. HFS classic / Mac OS Standard and HFS+/HFSX (RW; MDB/volume header, catalog B-tree, Unicode keys, extents overflow, inline xattrs, symlinks/devices).
23. OCFS2 (RW; max-compat volume, system files, extent lists, symlinks/devices, JBD2 journal).
24. GFS2 (RW; fresh lock_nolock volume, resource groups/bitmaps, hash dirs, journal, symlinks/devices).
25. UFS1 / FFS (RW; BSD fast filesystem, cylinder groups/bitmaps, direct+indirect, symlinks/devices, multiple CGs).
26. UFS2 (RW; 64-bit inodes, superblock @64K, direct+indirect, symlinks/devices, multiple CGs).
27. ReiserFS 3.6 (RW; B+tree, r5 hash, journal, tails/indirect, symlinks/devices).
28. APFS (RW; populated multi-volume containers: files/dirs/links/devices, inline and stream xattrs, split-volumes, NXSB/APSB, omap, fs-tree, apfsck-validated).
29. CP/M 2.2/3 (external `NyaFsAncientFs` plugin; 8.3 names, user areas, skew, extents; flat `ibm-3740` repack writer).
30. MFS / Macintosh File System (external `NyaFsAncientFs` plugin, read-only; flat 400K volumes).
31. Disk Copy 4.2 image wrapper (external `NyaFsAncientFs` plugin; unwraps MFS/HFS volumes).
32. StuffIt 1.x/3.x `.sit` archives (external `NyaFsAncientFs` plugin; method 0/13 data forks).
33. UNIX V6 / PDP-11 filesystem (external `NyaFsAncientFs` plugin; RX50/RD52, read-only).
34. Commodore DOS / `.d64` (external `NyaFsAncientFs` plugin; 1541 BAM/directory/file chains).
35. Amiga OFS/FFS / `.adf` (external `NyaFsAncientFs` plugin; 880K ADF reader + flat FFS repack writer).
36. Atari DOS 2.x / `.atr` (external `NyaFsAncientFs` plugin; flat directory, contiguous sectors, 720x128 repack writer).
37. Apple ProDOS 8 / `.po` (external `NyaFsAncientFs` plugin; seedling/sapling/tree, directories, flat-root repack writer).
38. TRS-80 DMK with CP/M (external `NyaFsAncientFs` plugin; Model 4 40T/18S/256B, read-only).
39. TRS-80 TRSDOS/LDOS (external `NyaFsAncientFs` plugin; DMK, track 20/17 directory, 3-sector granules, read-only).
40. Tandy CoCo Disk BASIC (external `NyaFsAncientFs` plugin; raw 35/40T `.dsk`, granule map).
41. ImageDisk `.imd` (external `NyaFsAncientFs` plugin; uniform-geometry raw sector extraction).
42. WOZ Apple II 5.25" (external `NyaFsAncientFs` plugin; 6-and-2 GCR, ProDOS order).
43. SCP Apple II flux (external `NyaFsAncientFs` plugin; PLL + 6-and-2 GCR, ProDOS order).
44. Ambarella ROMFS (external `NyaFsAmbaRomfs` plugin; flat AmbaRTOS blob table, read-only).
45. coreboot CBFS (external `NyaFsCbfs` plugin; `LARCHIVE` components + `ORBC` master header, read-only).
46. Samsung TEEGRIS TZAR (external `NyaFsTeegris` plugin; `startup.tzar` flat archive, directories synthesized from paths, read-only).

All built-in writers stream the image to the output (`WriteFsTo`); `build`/`store`
use this path when the target supports it, including filesystem slots in NAND/disk
layouts and multi-volume UBI. FIT/Android/CIMG/vendor containers still buffer
their payload (see `docs/build_plan.md`, «Ограничения»).

Extended attributes are kept in the generic filesystem model; they are written
for EXT2/3/4 (external block; inline and EA-inode values are read), F2FS
(inline/external), SquashFS (extended inodes + xattr table, including out-of-line
values), UBIFS (XENT + hidden xattr inodes) and preserved inside packages
(tar PAX, including root xattrs).

## Supported compression types
Supported at now:
1. GZip (RW)
2. LZMA (RW)
3. LZ4 (RW)
4. BZIP2 (RW)
5. XZ (R)
6. LZO (RW; lzop container)
7. ZStd (RW)

LZMA compression is provided by LZMA SDK package.
LZ4 compression is provided by FT.LZ4 package.
BZIP2 compression is provided by SharpZipLib package.
XZ compression is provided by SharpCompress package.
LZO compression is provided by NyaLZO library (Decompression code is ported from lzo1x_decompress_safe.c)
ZStd compression is provided by ZstdSharp package.

## Supported protocols
1. SFTP (server)
SFTP server is available for fast inspecting a content of loaded filesystem.

SFTP server is provided by [freesftpsharp](https://github.com/mikaelliljedahl/freesftpsharp/) and [FxSsh](https://github.com/Aimeast/FxSsh). freesftpsharp is slightly rewrited and adopted for virtual fs.

2. TFTP (client/server)
TFTP server is available to provide tftp-access to builded packages. TFTP client allow download and upload files.
TFTP support is provided by [tftp.net](https://github.com/Callisto82/tftp.net) library.

3. Remote filesystem transfers (NyaFs core + `NyaFsRemote.dll` / `NyaFsFtp.dll`)
SCP, SFTP, FTP and SSH `cat` transfers between the loaded filesystem and a device.
The core provides the transfer logic; plugins provide the protocols.
See [docs/remote.md](docs/remote.md).

## How to
There are need to add scp support to image and add version information (device id or other info).
Run image processing:
```
./NyaImageTool.exe <scriptfilename>
```

If program is running without args, it will start in interactive shell mode:
![Interactive shell](/docs/images/interactiveshell.png)

Script is list of commands:
```
# Load original FIT image (kernel+devtree+ramfs[cpio.gz])...
load original.fit

# Add scp support
include include/scp.module

# Add image version file
file etc/version.txt version.txt rwxr--r-- 0 0

# Store modified FIT image...
store modified.fit
```
Empty lines are skipped. Lines, which starts with '#' are comments and skipped too.

## Common commands
Include another script:
```
include <scriptpath>
```

Information about loaded images:
```
info
```

Versions of NyaImageTool, NyaFs, NyaLZO, NyaXZ and available plugins:
```
version
```

Reset program state, drop all images:
```
reset
```

Echo any text:
```
echo <text>
```

## Declarative layouts (build plans)

Instead of loading/editing/storing step by step, an image can be described in
YAML/JSON and built in one command:

```text
build <schema.yaml> <output>
```

Schemas cover NAND slots, disk MBR/GPT, standalone filesystems, multi-volume UBI,
ISO9660 (El Torito), FIT/Android and RKFW/SWUpdate templates. `size` is the
region/output length, `fs-size` is the filesystem volume size, and
`content.compression` compresses file/blob/dir payloads.

```yaml
schema: 1
format: nand
options: { page: 2048, oob: 0, block: 131072, blocks: 2048 }
children:
  - { name: boot, offset: 0x0, size: auto, kind: raw,
      content: { file: inputs/bootloader.bin } }
  - { name: rootfs, offset: 0x200000, size: auto, kind: filesystem,
      format: cpio, content: { dir: inputs/rootfs, compression: gzip } }
```

`mkimage <format> <schema>` creates an editable session plan (including a
standalone filesystem; save it with `store out ramfs <format>`), and
`layout export`/`layout validate` convert between images and schemas.

See [docs/cli.md](docs/cli.md), [docs/build_plan.md](docs/build_plan.md) and
[docs/fs_plugin.md](docs/fs_plugin.md).

## Commands for image loading
Default load command (type and image format autodetect):
```
load <filename>
```

### Composite images
Load only one image from FIT image, where imagetype is "kernel", "ramfs" or "devtree":
```
load <filename.fit> <imagetype> fit
```

### Ramfs image
Load fs from legacy image:
```
load <filename.legacy> ramfs legacy
```
Load fs from compressed file (cpio, ext2, squashfs image):
```
load <filename.ct> ramfs <compression>
```
(compression) is "gzip", "lz4", "lzma", "bzip2", "zstd", "lzo"

Load fs from cpio file:
```
load <filename.cpio> ramfs cpio
```
Load fs from ext2 image:
```
load <filename.ext2> ramfs ext2
```
Load fs from squashfs image:
```
load <filename.sqfs> ramfs squashfs
```
Load fs from cramfs image:
```
load <filename.cramfs> ramfs cramfs
```
Load fs from romfs image:
```
load <filename.romfs> ramfs romfs
```

### Kernel image
Load kernel from raw binary image:
```
load <filename.raw> kernel raw
```
Load kernel from archived image:
```
load <filename.ct> kernel <compression>
```
(compression) is "gzip", "lz4", "lzma", "bzip2", "zstd", "lzo"

Load kernel from legacy (uImage, zImage) image:
```
load <filename.img> kernel legacy
```

### Device tree blob
Load device tree from dtb:
```
load <filename.dtb> devtree dtb
```

Load device tree from compressed file (dtb image):
```
load <filename.ct> devtree <compression>
```
(compression) is "gzip", "lz4", "lzma", "bzip2", "zstd", "lzo"

## U-Boot environment

`NyaFsUboot` plugin edits environment images; CRC32 is verified on load and
recalculated on save. A binary environment is also a normal `load` image `env`:

```
load <env.bin>
env get bootcmd
env set bootdelay 5
store <env-new.bin> all env
```

The standalone command form is:

```
env load <env.bin>
env list
env get <key>
env set <key> <value>
env unset <key>
env import <env.txt>
env export <env.txt>
env save <env-new.bin>
env new 128K
env size 64K
env layout 5 0
env redundant on|off
```

`env.txt` contains one `key=value` per line; empty lines and `#` comments are ignored.

## Commands for image saving
To store images to legacy or FIT format, there is need to specify os/arch of these images, if they was loaded from images without such info (cpio, gz). 

### Composite images
Store data as FIT image:
```
store <filename.fit>
```

Store an edited legacy image (any legacy type) back:
```
store <out.uImage> all legacy
```

### Ramfs images
Store fs as legacy image:
```
store <filename.legacy> ramfs legacy
```
Store fs as compressed cpio/ext2 archive:
```
store <filename.fs.ct> ramfs <compression>
```
(compression) is "gzip", "lz4", "lzma", "bzip2"

Store fs as romfs image:
```
store <filename.romfs> ramfs romfs
```

Store fs as cramfs image:
```
store <filename.cramfs> ramfs cramfs
```

Store fs as squashfs image:
```
store <filename.cpio> ramfs squashfs
```

Store fs as ext2 image:
```
store <filename.ext2> ramfs ext2
```

Store fs as EROFS image (LZ4, with uncompressed fallback):
```
store <filename.erofs> ramfs erofs
```

Store fs as cpio file:
```
store <filename.cpio> ramfs cpio
```

### Kernel images
Store kernel as raw binary file:
```
store <kernel.raw> kernel raw
```
Store kernel as compressed image:
```
store <kernel.ct> kernel <compression>
```
(compression) is "gzip", "lz4", "lzma"

Store kernel as uncompressed legacy file:
```
store <kernel.uImage> kernel legacy
```

### Device tree
Store device tree as dtb:
```
store <filename.dtb> devtree dtb
```

## Export files from image
Exporting files and folders to specified directory. If directory not exists, it will be created 
```
export <path>
```

## Commands for modify image parameters:
Update filesystem type:
```
set ramfs filesystem <fs>
```
(fs) is one of 'ext2', 'squashfs', 'cramfs', 'romfs', 'f2fs', 'iso9660', 'exfat', 'erofs', 'yaffs', 'yaffs2', 'jffs', 'jffs2' or 'cpio'.

CramFS output endian (default little-endian; auto-detected on load):
```
set ramfs cramfs.endian <big|be|little|le>
```

Change squash compression type:
```
set ramfs squashfs.compression <compression>
```
(compression) is one of "gzip", "lzma", "lz4", "zstd"

F2FS per-file compression and compression cluster size:
```
set ramfs f2fs.compression <none|zstd|lz4|lzo|lzorle>
set ramfs f2fs.compression.cluster <16K|32K|64K|...|1M>
```
Cluster size must be a power of two between 16K and 1M (default 16K).

Update target OS for image:
```
set <imagetype> os <ostype>
```
(imagetype) is "ramfs" or "kernel", or "all"

(ostype) is FIT os variants: "linux", etc...

Update target architecture for image:
```
set <imagetype> arch <arch>
```
(imagetype) is "ramfs", "kernel", "devtree" or "all"

(arch) is FIT arch variants: "arm", "arm64", "x86", "x86_64", etc.

Set image name (used in Legacy format):
```
set <imagetype> name <imagename>
```

Set compression type (for FIT/legacy):
```
set <imagetype> compression <compression>
```
(compression) is "none", "gzip", "lzma", "lz4", "bzip2", "zstd"

Set entry address (for kernel):
```
set kernel entry <hexaddress>
```

Set data load address (for kernel):
```
set kernel load <hexaddress>
```

## Commands for modify fiolesystem content:
Standart arguments for fs commands:
(path) -- path in image filesystem
(localpath) -- path in local filesystem (Windows etc)
(mode) -- unix-like mode like "rwxr--r--"
(user) -- user id. 0 for root
(group) -- group id. 

Add directory:
```
dir <path> <mode> <uid> <gid>
```

Add file:
```
file <path> <localpath> <mode> <uid> <gid>
```

Update file content:
```
file <path> <localpath>
```

Add symlink to <target>:
```
slink <path> <target> <mode> <uid> <gid>
```

Add char device:
```
char <path> <major> <minor> <mode> <uid> <gid>
```

Add block device:
```
block <path> <major> <minor> <mode> <uid> <gid>
```

Add socket:
```
sock <path> <mode> <uid> <gid>
```

Add fifo:
```
fifo <path> <mode> <uid> <gid>
```

Remove file or dir or etc with excluded pathes (allowed * for mask):
```
rm <path1> [<path2>] [<path3>] [-<exclude1>] [-<exclude2>]
```

Change file mode:
```
chmod <path> <mode>
```

Change file owner and group (names are resolved through `/etc/passwd` and
`/etc/group`; numeric ids still work):
```
chown <path> <user>[:<group>]
chown <path> <user> <group>
chgrp <path> <group>
```

User/group database editing (`/etc/passwd` and `/etc/group` are updated in the
loaded filesystem; `/etc/shadow` is not touched):
```
user list
user add <name> <uid> <gid> [home] [shell]
user del <name>
group list
group add <name> <gid>
group del <name>
group adduser <user> <group>
group deluser <user> <group>
```

See [`docs/identity.md`](docs/identity.md) for details.

Set an extended attribute (UTF-8 value, or `0x`-hex; `-` removes):
```
xattr <path> <name> <value>
```

## Packages

A package is one file (`.nyapkg`): gzip(tar) or zstd(tar) with a `PACKAGE` control file
(`key: value` lines; unknown keys are preserved, so the format is extensible)
and a `data/` tree. Metadata can carry name, version, arch, os, description and
arbitrary extra fields; configuration/settings files can be shipped inside a
package as ordinary files. Extended attributes are preserved in the package
(PAX `SCHILY.xattr.*`) and restored on `pkg add`; device nodes and FIFOs are
preserved as tar entry types.

Create a package from a subtree of the current in-memory filesystem or from a
local directory:
```
pkg create <file.nyapkg> <fs-path> <name> <version> [gzip|zstd]
pkg createdir <file.nyapkg> <local-dir> <name> <version> [gzip|zstd]
```
If target arch/os are set (`set ... arch/os`), they are stored in the metadata.

Metadata can carry `depends`, `conflicts`, `provides`, `description` and arbitrary
extra fields. Version operators in specs: `>=`, `<=`, `=`, `>`, `<`. Edit an
existing package (repacked with the same compression):
```
pkg meta <file.nyapkg> depends "lib>=1.0"
pkg meta <file.nyapkg> provides "virtual-lib=1.0"
pkg meta <file.nyapkg> description -      # "-" removes the field
```

Print all package metadata fields and the entry count:
```
pkg info <file.nyapkg>
```

Install package data into the current filesystem; the package is skipped when
its arch/os does not match the target:
```
pkg add <file.nyapkg>
```

Install a directory of `*.nyapkg` files with dependency/conflict resolution
(`depends`/`provides`/`conflicts` are honoured, packages are installed in
dependency order):
```
pkg adddir <dir-with-*.nyapkg> <root-package>
```
`pkg add` checks one package against the already-installed database; `adddir`
resolves the graph among candidate packages.

## Services
```
service <name> <command>
```
At now available only one service: 'sftp'.
Commands is 'start', 'stop' or 'status'.

## Interactive shell commands
Print active directory:
```
pwd
```

Change active directory:
```
cd <path>
```

List items in active dir:
```
ls
```

List items in other dir:
```
ls <path>
```

## Variables
Variables can be defined with command:
```
var <name> <value>
```
or
```
var <name>
```
Variable names starts with $: $image, $path etc.

Variables can be used instead parameters:
```
var $image zynq.fit
load $image
```

Variables can be used in conditions. If variable defined, command line will be executed.
```
<var>? <command> <args...>
```
Example:
```
# Define image1 variable
var $image1

# Update some config based on condition:
$image1? file etc/config.cfg files/image1/config.cfg
$image2? file etc/config.cfg files/image2/config.cfg
```

As variant, variables can contain part of path:
```
var $image image1
echo Image is $image
file etc/config.cfg files/$image/config.cfg
```

## Plugins
Plugin is a dll that contain adiitional functionality.
Available plugins:
1. NyaFsSftp.dll
2. NyaFsLinux.dll
3. NyaFsTFtp.dll
4. NyaFsFiles.dll
5. NyaFsRemote.dll
6. NyaFsFtp.dll
7. NyaFsNfs.dll
Plugins must be placed at 'plugins' folder, then they will be loaded on app startup.

## SFTP plugin (NyaFsSftp.dll)
Default server port is 22.
Start server:
```
service sftp start
```
Stop server:
```
service sftp stop
```
Information about server parameters:
```
service sftp info
```
Port selection (while server is stopped):
```
service sftp set port <port>
```
The server answers OpenSSH keepalive requests (`keepalive@openssh.com`), so the WinSCP "send null packets" workaround is no longer required.

## NFS plugin (NyaFsNfs.dll)
Exports the loaded filesystem over NFSv3 (TCP and UDP, MOUNTv3 and portmapper included).
Start server:
```
service nfs start
```
Stop server:
```
service nfs stop
```
Information and options (before start):
```
service nfs info
service nfs set port <port>          # default 2049
service nfs set mountport <port>     # default 20048
service nfs set portmap <port>       # 0 disables, default 111
```
Linux mount example:
```
sudo mount -t nfs -o nfsvers=3,proto=tcp,port=2049,mountport=20048,nolock 192.168.1.10:/ /mnt/nya
```
Changes are in memory; use `store` to save the image. There is no authentication or locking — use only on a trusted network and with `nolock`.
See [docs/nfs.md](docs/nfs.md) for details.

## TFTP plugin (NyaFsTFtp.dll)
Default server port is 69.
Start server:
```
service tftp start
```
Stop server:
```
service tftp stop
```
Port selection (while server is stopped):
```
service tftp set port <port>
```
Information about server parameters:
```
service tftp info
```
Directory selection (while server is stopped):
```
service tftp set dir <directory>
```

Serve different images by requested filename:
```
tftpimage add zImage loaded:kernel
tftpimage add board.dtb loaded:dtb
tftpimage add rootfs.cpio loaded:fs:cpio
tftpimage add file.bin C:\images\file.bin
tftpimage list
tftpimage remove zImage
```
`loaded:fs[:format]` builds the current filesystem (default format is native, or CPIO when unknown). This is useful for netboot: the device asks for `zImage`/`rootfs.cpio`/`board.dtb`, and the server returns the loaded image parts. The same mapping is available as `service tftp set image <name>=<source>`.
See [docs/tftp.md](docs/tftp.md) for details.

Downloading from remote tftp server:
```
tftpget <filename> <server> <remotefilename>
```
(filename) - filename of file to write received data
(server) - ip or hostname of remote server
(remotefilename) - filename of requested file on server

Uploading to remote tftp server:
```
tftpput <filename> <server> <remotefilename>
```
(filename) - filename with content of sended file
(server) - ip or hostname of remote server
(remotefilename) - filename of target file on server

## Remote transfers (NyaFs core + NyaFsRemote.dll / NyaFsFtp.dll)

Copy a file or directory between the loaded filesystem and a remote device:
```
remoteget <protocol> <host[:port]> <login> <pass> <fs-path> <remote-path>
remoteput <protocol> <host[:port]> <login> <pass> <fs-path> <remote-path>
```
Protocols: `ssh`, `scp`, `sftp`, `ftp`. `ssh` uses a `cat` exec channel and works
on devices without SFTP/SCP. Directory transfers are recursive. `ssh`/`scp`/`sftp`
require `NyaFsRemote.dll`; `ftp` requires `NyaFsFtp.dll`. The old `copysshfrom`
command remains as an alias for `remoteget ssh`; `ftpget`/`ftpput` remain as
aliases for `remoteget ftp`/`remoteput ftp`.

Instead of `<login> <pass>`, use an auth profile to keep secrets out of scripts:
```
remoteauth add <name> <login> <password>
remoteauth addkey <name> <login> <key-file> [passphrase]
remoteget ssh <host[:port]> @<name> - <fs-path> <remote-path>
```
`remoteauth list`, `show`, `remove`, `path` manage profiles. SSH supports
passwords and private keys (with passphrase); FTP is password-only.
See [docs/remote.md](docs/remote.md) for storage paths and details.

## Operations with local files (NyaFsFiles.dll)
Copy file on local filesystem:
```
copy <src> <dst>
```
(src) - filename of file to be copied
(dst) - filename of new file

Download file from http/https:
```
download <filename> <url>
```
(filename) - filename of file to write received data
(url) - url of remote file

Remove file from local filesystem:
```
remove <filename>
```

Load local directory to filesystem:
```loaddir <path> <localdir> <dirmode> <filemode> <user> <group>```
Example:
```loaddir /tmp/xxx include/xxx rwxr-xr-x rw-r--r-- 0 0```

Load files from zip archive to filesystem:
```loadzip <path> <zippath> <dirmode> <filemode> <user> <group>```
Example:
```loadzip /www www.zip rwxr-xr-x rw-r--r-- 0 0```


## Linux-specific operations (NyaFsLinux.dll)
List of all users (from /etc/passwd; names/groups come from the core identity
database, shadow status from /etc/shadow):
```
lsusr
```

Linux account administration (requires `NyaFsLinux`):
```
useradd <name> <uid> <gid> [home] [shell]
usermod <name> <home> <shell>
usermod <name> <uid> <gid> <home> <shell>
userdel <name>
groupadd <name> <gid>
groupdel <name>
```

`useradd` creates the home directory when its parent exists and adds a locked
shadow entry (`!`) when `/etc/shadow` is present.

List of password hashes (from /etc/shadow):
```
lshashes
```

Example of users inspection:
![Interactive shell](/docs/images/plugins/linux_lsusr.png)

Set new password for user (/etc/shadow will be updated, SHA-512 hash is used by default):
```
mkpasswd <user> <password>
```

Check user password - is password valid for this user:
```
passwd <user> <password>
passwd <user>
```
(password) - password to check. If field is not specified, user will be checked for empty password.

Find user password from list of passwords (bruteforce, very slow, but applicable for finding which password from list of used passwords was used in loaded rootfs)
```
findpasswd <user> <listfilename>
```
(listfilename) is filename of file, which contains a list of passwords to check.

