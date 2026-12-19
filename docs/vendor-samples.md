# Vendor sample sources

Where to get real firmware images for the formats still on the backlog. Each
entry records what was actually tried, so the next session does not repeat the
search.

## Verified samples

### Dashcams (Novatek NVTPACK)

- Public downloads (2026-12-19):
  - Viofo `A119V3` — `https://viofotech.com/download/firmware/A119V3/FWA119V3.bin`
    (5,675,528 B; corpus `private/vendor-raw/dashcam-viofo-a119v3.bin`):
    NVTPACK 4 partitions, BCL1/U-Boot children.
  - Viofo `A329S` — `https://viofotech.com/download/firmware/A329S/FWA329S.bin`
    (93,684,808 B, same NVTPACK layout; documented by
    `ryjones/ViofoFirmwareThingy`).
  - Viofo `A129` — `https://viofotech.com/download/firmware/A129/FWA129.bin`
    (3,367,188 B; old BCL1 container).
  - 70mai A810S — `350d/70Mai_A810S_Firmware` `FW98529A.zip`
    (`FW98529A.bin`, 106,137,484 B; corpus
    `private/vendor-raw/dashcam-70mai-a810s.bin`): NVTPACK 7 partitions, CKSM
    rootfs/app payloads (UBI/BCL1).
  - 70mai A800S — `350d/70Mai_A800S_Firmware` `FW_DR2800_2.2.31ww.zip`
    (`FW_DR2800.bin`, 55,636,051 B; corpus
    `private/vendor-raw/dashcam-70mai-a800s.bin`): MStar PackTime script +
    10 partitions (CIS/IPL/uImage/initramfs/SquashFS/UBIFS); plugin
    `image.packtime` in new project `Plugins/NyaFsMStar`; tests
    `MStarPackTests`.
- Plugin `image.nvtpack` in `Plugins/NyaFsNovatek`; docs `docs/dashcams.md`;
  tests `NvtPackTests`.

### SJCAM SJ8 Pro / SJ10 Pro (Ambarella H22)

- Local archives `G:\TEMP\sjcam` (2025-07 releases):
  - `SJ8Pro_V1.5.2APW_20250513-cfn.zip` → `SJ8_FWUPDATE.bin` (53,441,848 B;
    corpus `private/vendor-raw/sjcam-sj8pro-cfn-1.5.2.bin`)
  - `SJ8Pro_V1.5.2APW_20250513-RTW.zip` → `SJ8RTW_FWUPDATE.bin` (corpus
    `sjcam-sj8pro-rtw-1.5.2.bin`)
  - `SJ10Pro_DualScreen_RTL_V1_1_V1.1.8_20250703.zip` →
    `SJ10PRO_RTL_FWUPDATE_V1_1.bin` (52,630,392 B; corpus
    `sjcam-sj10pro-rtl-1.1.8.bin`)
- All are Ambarella FwMod/AmbaSysFW images (magic `0x8732DFE6`, 5 sections):
  ROMFS H22 (`layout=h22`) for SJ8 Pro and `layout=sj10` (256-byte names,
  268-byte entries, header `0x22000`) for SJ10 Pro, plus SquashFS. Each zip
  also has a 16-byte `.ch` MD5 sidecar.
- Extended `fs.ambarella-romfs` with `sj10` auto-detection; plugin
  `image.ambarella-fw` already parses all three. Tests `AmbaFirmwareTests`
  (real SJCAM section + ROMFS CRC checks).

### Ambarella H22 (AKASO Brave 8 / SJCAM SJ8 Pro)

- Public repo `Fexiven/ambarella-firmware-tools` (GPLv3) ships
  `AmbaSysFW_2.4.bin` (49,485,007 B) and `AmbaSysFW_3.1.bin` (49,622,031 B);
  copied to corpus `private/vendor-raw/ambarella-akaso-brave8-2.4.bin` and
  `ambarella-akaso-brave8-3.1.bin`. They are Ambarella FwMod/AmbaSysFW images
  with 6 sections (ROMFS H22, SquashFS, DTB, raw ARM/DSP).
- Plugin `image.ambarella-fw` in new project `Plugins/NyaFsAmbarella`;
  `fs.ambarella-romfs` extended for the H22 ROMFS layout (magic-first, 76-byte
  entries with CRC32). Docs `docs/ambarella.md`; tests `AmbaFirmwareTests`.

### SDR devices (PlutoSDR, HackRF, Airspy)

- Public releases (2026-12-19):
  - `analogdevicesinc/plutosdr-fw` `v0.40`: `pluto.frm`, `pluto.dfu`,
    `boot.frm`, `boot.dfu`, `uboot-env.dfu` (FIT/Zynq/U-Boot env; DFU suffix
    now stripped by `image.dfu`).
  - `greatscottgadgets/hackrf` `v2026.01.3`: `hackrf_one_usb.bin`/`.dfu`
    (LPC DFU prefix + DFU suffix + raw Cortex-M), Pro/Jawbreaker/rad1o too.
  - `airspy/airspyone_firmware` `v1.0.0-rc10`: `airspy_rom_to_ram.bin`,
    `iram_dfu_util_spiflash.bin.hdr` (LPC DFU prefix + raw Cortex-M).
- Corpus `private/vendor-raw/sdr-*`; plugin `image.dfu` in
  `Plugins/NyaFsMcuImage`; docs `docs/sdr.md`; tests `DfuTests`.

### Micca digital photo frames (Actions)

- Micca support downloads (`miccatron.com`, 2026-12-19):
  - `micca-classic-series-digital-photo-frames-n7-n8-n10` page ->
    `micca-n7-firmware-180731.zip` (`fwimage.upg`, Actions FWU `0x7e`,
    6,413,824 bytes) and N8/N10 zips;
  - `micca-neo-series...m123a-m-m153a-m` -> `micca-m123am-firmware-170906.zip`
    (`fwimage.upg`, 6,999,552 bytes);
  - `micca-15-inch-...-m1503zm` -> `micca-m1503zm-firmware-20151111-1.zip`
    (`AMAMUPUP.bin`, ActionsFirmware EZTool v1.06, 3,076,096 bytes);
  - `micca-m1003z` -> `micca-m1003znk-firmware-20150428-1.zip`
    (`AMAMUPUP.bin`, 3,270,144 bytes).
- Corpus samples: `private/vendor-raw/micca-m1503zm-AMAMUPUP.bin` and
  `private/vendor-raw/micca-n7-fwimage.upg`. Plugin project
  `Plugins/NyaFsActions`; docs `docs/actions-firmware.md`.

### Sercomm

- `github.com/k-marios/Gr_ISP_Router_Firmware` — `Cosmote/Sercomm/` holds real
  Sercomm images: `Speedport_W_724V_Type_Ci/09071601.00.033A.img` (33 MB, type 1,
  `kernel_rootfs` JFFS2 + `bootloader`), 18 images under `Speedport_Plus_1`
  (`09022001.*.img`) and `Speedport_Plus_2` (`*.pkgtb`, RDK-based).

### Spreadtrum/Unisoc PAC

- `archive.org/details/flyiq436files` — `IQ436_SW_20140315_SW10_FLY.pac`
  (262,330,888 bytes). Real Spreadtrum package, 21 entries (`FDL`, `FDL2`,
  `NV`, `SPLLoader`, `DSP`, `Modem`, `BootImg`, `Recovery`, `System`,
  `UserData`, `UBOOTLoader`, `SC7710G.xml`, ...). Header and table fit in the
  first 64 KiB, so the header can be fetched with a `Range` request; the corpus
  sample `private/vendor-raw/spd-pac-head.bin` is exactly that prefix.
- `archive.org/details/irbis-tz-185-full-service-pack-twrp-root-stock` —
  another PAC inside a 1.3 GB RAR (not downloaded).
- Reference implementations: `iscle/unpac` (`main.c`, struct layout),
  `divinebird/pacextractor`, `NasdaqGodzilla/UNISOC_SPRD_PAC_UNPAC`.

## Sources checked, sample not extracted yet

### Samsung DHTB

- `archive.org/details/fwatlas-samsung-sm-t280-t280xxu0aql1` and friends —
  full SM-T280 firmware ZIPs (~1.1 GB). Inside there are Odin
  `*.tar.md5` members; the AP tar is 1.9 GB uncompressed, so `boot.img` needs a
  streaming tar extraction over a range download.
- Header spec/工具: `osm0sis/dhtbsign`, `19atlas/appendheader`.
- Two random `boot.img` files from archive.org were checked and are **not**
  DHTB (one is `ANDROID!`, the other a bare ARM image), so the magic is not
  universal across Samsung devices.

### Sercomm (`sErCoMm`)

- Format is fully documented (and MIT) in `Psychotropos/sercomm_fwutils`:
  0xA0 header, `Type1`/`Type2` keys derived from the firmware version/IV/size
  with MD5, AES-256-CBC body, then a gzip stream of 32-byte-fixed records
  (`name`, `size`, `version`, payload). `jte/sercomm_fwutils_new` has a newer
  Python 3 decryptor.
- `archive.org/details/backup.-7z` — Sercomm H300S flash backup (mtd0..mtd12:
  boot, part_map, u-boot-env, kfs1/kfs2, xml_config, app_data). These are raw
  partitions, not an upload image, so they do not exercise the 0xA0 container.
- Telekom Speedport images were checked (`telekom-speedport-smart-firmware`,
  `firmware-speedport-w920v`): the Smart 2 image starts with random-looking
  bytes, Smart 4 with `MODEL:SMART4,SW_`, W920V with `./var/`, none contain
  `sErCoMm` in the first KiB. They are not Sercomm upload images.
- The `jte/sercomm_fwutils_new` README lists **tested** Sercomm images by name:
  `firmware-speedport-w724v-typc-v09011603-06-010.img`,
  `firmware-speedport-entry2-v090126-2-6-009-0.img`,
  `firmware-speedport-neo-v090128-2-6-008-0.img`. Those are the best targets:
  they are Speedport builds that go through the 0xA0 Sercomm container. Not on
  archive.org and no stable Telekom URL is known yet; `nikolas-n/Speedport-Plus-Cosmote-Router`
  is the related repo to check for mirrors. **Found**: the images above are in
  `k-marios/Gr_ISP_Router_Firmware`.
- Implementation is already in place: `NyaFsSercomm` (`image.sercomm`) parses
  type1/type2 headers, derives the AES key, decrypts stage 2 and lists the gzip
  records (round-trip tested). The Speedport images above remain the
  field-validation target.

### Rockchip RKBoot (`BOOT`)

- **Sample found**: `archive.org/details/yk976-rk3188-rk616-act8931-MCP-HB-8312-9.7_1024x768_gsl3680-f2035b2035-8188-4.4-20141128`
  — the 25 MB `YK976_HB_PCBA测试小固件-20141129.img` is an RKFW image whose
  `MiniLoaderAll.bin` starts at `0x66` (tag `BOOT`, 197,082 bytes, CRC ok).
  Extracted as `private/vendor-raw/rkboot-rk3188-loader.bin`; entry names
  `3188_LPDDR2_300MHz_`, `rk30usbplug`, `FlashData`, `FlashBoot`.
- Spec: `rockchip-linux/rkdeveloptool` (`RKBoot.h`, `RKBoot.cpp`, `crc.cpp`).
- `apxii/rkboottools` documents the older RK3188 SD-boot RC4 variant.
- Note: `rkbin/RKBOOT` now ships only `.ini` configs, no loader binaries.

### HP BDL (`ibdl`)

- HP printer firmware from `archive.org/details/lj4700fw-46.035.3`
  (`*.rfu`) was checked: it is a PJL wrapper (`ESC%-12345X@PJL JOB`), not
  `ibdl`. No `ibdl` sample found yet.
- **Format spec found**: `theubusu/unixtract` `src/formats/bdl/{mod.rs,include.rs}`
  documents the container: 4-byte `ibdl` magic, versions, `pkg_count`,
  256-byte date/manufacturer/model/version/info strings, a `pkg_count` table of
  `(u64 offset, u64 size)`, then packages with `ipkg` magic, 256-byte
  version/manufacturer/name and a 276-byte entry table `(name[256], u64
  offset, u64 size, u32 crc32)`. Data offsets are relative to the package.
  A parser can be written and validated with a generated fixture.
- Implementation: `NyaFsBdl` (`image.bdl`) parses the container, the `ipkg`
  packages and the entry table, exposing files as lazy children (synthetic
  fixtures). A real `.bdl` remains the field-validation target.

### PX4 (`.px4`)

- **Samples found**: GitHub releases of `PX4/PX4-Autopilot` ship `.px4` assets
  (e.g. `modalai_voxl2-io_default.px4`, 54,033 bytes in v1.18.0).
- Format: the file is **plain JSON** (`{ ... }`), not a binary container:
  `magic` = `PX4FWv2`, `board_id`, `board_revision`, `version`, `summary`,
  `description`, `build_time`, `git_identity`, `git_hash`, `image` (base64 of
  the firmware, `image_size`/`image_maxsize`), `parameter_xml` and
  `airframe_xml` (base64 of zlib-compressed XML, `*_size` fields),
  `mav_autopilot`. A `image.px4` plugin would decode `image`, inflate the two
  XML blobs and expose them as children; straightforward to implement.

### LXL (`LXL#`), NXP/Android NB0, Samsung TZAR

- **LXL spec found**: `openwrt/firmware-utils` `src/lxlfw.c` (Luxul firmware):
  packed header `LXL#`, u32 version (0..3), u32 header length, v1 `flags` +
  `board[16]`, v2 `release[4]`, v3 `blobs_offset`/`blobs_len`. The firmware
  image starts at `hdr_len`; `blobs_offset` points at `D#` records
  (`u16 type`, `u32 len`; type 1 = certificate, type 2 = signature). A parser
  and a synthetic fixture are straightforward.
- Implementation: `NyaFsLuxul` (`image.lxl`) parses v0-v3 headers, exposes the
  payload as `image` and the `D#` certificate/signature blobs (synthetic v1/v3
  fixtures). A real Luxul download is still the field-validation target.
- **NB0 validated with a real file (header range-read)**: 
  `archive.org/details/ta-1025-recovery-tools` -> `PLE-3320-0-00WW-A02.zip`
  (2,071,509,010 B) holds a single `PLE-3320-0-00WW-A02.nb0` (4,817,871,623 B
  uncompressed). Fetching only the first ZIP member block and inflating it gives
  the 47-entry table: `*.mlf`, Qualcomm firehose/GPT/program XML, `tz`/`sbl1`/
  `rpm` (duplicated), `splash`, `boot`, `system` (4.5 GB), `recovery`, `NON-HLOS`,
  `*.img.ext4`, `md5.dat`, `NvDefinition.xml`. The last entry ends exactly at
  4,817,871,623 and every record is contiguous, so the parser's
  "last-entry-ends-at-EOF" gate matches real data. The file is never downloaded
  in full; the 3 KB header fixture is used by the tests.
- **TZAR confirmed**: magic `7F A5 54 41` (u32 LE `0x4154A57F`), header
  `magic, flags=0x01000000, total_size, file_count`, then
  `i32 name_len, i32 data_len, name+NUL, data`. Real sample:
  `drivers/misc/tzdev/startup.tzar` in Samsung kernel trees (Exynos9820,
  `ravindu644/samsung_exynos9820_stock`, 5,044,890 B) with 27 files; implemented
  as `fs.tzar` in `NyaFsTeegris`. The TEEGRIS gist's `convert_teegris_tas.py` is
  a different container (8-byte prefix + ELF Trusted Application).

### D-Link cameras (MH01 / R95 / Salted__)

- Samples exist on archive.org (`dlink-dcs-932l`, `D-Link_DCS-8300LHV2_1.07.B02_6b2c6`,
  `D-Link_DCS-6100LHV2_*`, Product CD for DCS-930L), but they are not MH01:
  `DCS8300LHV2Ax_FW107B02.bin` starts with `Salted__` (OpenSSL, salt
  `297b555294b23871`, 3,051,536 bytes of ciphertext).
- Tried all public delink passphrases (16 MH01 + 4 R95 + DAP-1610) with the
  SHA256 and MD5 `EVP_BytesToKey` KDF and AES-128/256: none decrypts to a
  known magic. The camera key for this family is not public.
- `DCS-932L_REV_A/B` tarballs (38-50 MB) are the older uImage + LZMA
  ROMFS/CPIO family from dose.0wnz.at, not an encrypted container.
- **DCS-8000LH flash dump** found: `5SeanSean/team-Sean-fw` `dcs-8000lh.bin`
  (16 MiB). It is not MH01 but a raw SPI-NOR dump (`mtdparts=m25p80`: boot,
  pib, userdata, db, log, dbbackup, logbackup, kernel, rootfs). `inspect`
  already handles it: U-Boot, uImage kernel (linux_3.10) and a SquashFS
  rootfs (`/ipca`, `/dcp`, `/signalc`). The regression harness does not load
  `NyaFsFlashLayout` yet, so it was not added to the corpus.

## Search tools that worked

- `archive.org/advancedsearch.php` (JSON) and the metadata API — best source of
  real vendor images, no bot checks. Range requests work.
- `api.github.com/search/repositories` — finds unpacker projects and specs.
- `grep.app` API (`https://grep.app/api/search?q=...`) — code search without a
  token (DuckDuckGo/Bing/Mojeek were blocked or returned spam during this
  session).
- `support.d-link.ru/pub/Router` with a 1 req/s scanner (`tools/dlink_survey.py`).

Range access is the key trick for big images: read the ZIP central directory
from the tail, then fetch only the member of interest (used for PAC and for the
HP/Samsung probes above).
### Reolink / Swann PAK

- Format (MIT): `pakler` 0.2.0 (`PAK_MAGIC = 0x32725913`) and `reolinkfw` 2.0.0.
- Sample index: `AT0myks/reolink-fw-archive` `pak_info.json` (929 firmwares with
  parsed metadata and Reolink CDN URLs).
- Real sample used: `D400_136_20121001.zip` (4.9 MB) from
  `reolink-storage.s3.amazonaws.com`; the single member is a 5 068 155-byte
  `.pak` (32-bit, type 0x2902, 11 sections + 11 MTD parts, header 1552).
  Sections: loader/ext/uitron(BCL1)/uboot/kernel(uImage, Linux 4.1.0)/fs(SquashFS);
  stored CRC32 0x3463a318 matches the documented algorithm.
- Implemented as `image.pak` in `NyaFsPak`; the 1552-byte header is a test
  fixture, the full file lives in the corpus.

### INSTAR (BNEG / update.pkg)

- Downloads: `https://wiki.instar.com/en/Downloads/...`; direct files live under
  `https://wiki.instar.com/dl/<MODEL>/` (e.g. `IN-2905/Firmware_57_35_2_59.bin`).
- **BNEG** spec: `armijnhemel/binaryanalysis-ng` `instar_bneg.ksy` (MIT) and
  `onekey-sec/unblob` `handlers/archive/instar/bneg.py`. Real IN-2905 v2 sample:
  `BNEG` 1.1, kernel 740 272 (ZIP with `linux.bin`, bFLT), rootfs 986 112 (big-endian
  ROMFS, 115 entries). Implemented as `image.bneg` in `NyaFsInstar`; corpus
  `private/vendor-raw/instar-in2905v2-57.35.2.59.bin`.
- Newer cameras (IN-8015 etc.) ship `update.pkg`: a ZIP variant whose local headers
  use `PK\x03\x07`, 420 entries, no `PK\x05\x06` EOCD (custom trader). Sample
  `IN-8015_FW_4.1.2.48_WebUI_3.3.(378)_update.zip` (9.1 MB). Implemented as
  `archive.instar-pkg` (`InstarPkgArchivePlugin`): permuted local/central/EOCD
  signatures + 128-byte trailer, 368 files; corpus
  `private/vendor-raw/instar-in8015-update.pkg`.

### Anjvision / Anjoy (`ANJOY888`)

- Spec (partial): `OpenIPC/python-anjoy` `anjoy/firmware.py` — magic + checksum
  + length (checksum marked TBC there).
- Samples: `https://tehno32.ru/download/anjvision_firmware` mirrors vendor `.bin`
  files (FCA30/MC300/MC500/MC800...), official index
  `https://www2.anjvision.com/download/`. Three files checked: all start with
  `ANJOY888`, `total_size` equals the file size.
- Inner layout (reverse-engineered from FCA30/MC300/MC500L): u32 version=3,
  u32 kernel offset (always 0x614), u32 kernel size, u32 **kernel CRC32** (standard,
  verified), model string (`FH8852V200_LINUX`, `MSTAR_I6_LINUX_3...`), zero padding,
  uImage kernel, SquashFS rootfs to EOF. Outer checksum algorithm still unknown.
- Implemented as `image.anjoy` in `NyaFsAnjoy`; corpus
  `private/vendor-raw/anjoy-fca30-3.0.6.5.bin` (6 353 588 B, Linux-4.9.129,
  SquashFS rootfs).

### Parrot PLF (`PLF!`)

- Firmware server: `https://firmware.parrot.com/` (versions index
  `https://firmware.parrot.com/Versions/index.html`); direct example
  `https://firmware.parrot.com/Drones/090c/4.7.1/ALL/bebop2_update.plf` (25 278 808 B).
- Spec: `InfectedPacket/vulture` (`plf.bt` 010 template + `vulture.py`, MIT).
- Real sample: 1313 entries (122 dirs, 799 files, 388 symlinks), partitions
  `part_config` (0x0B), `part_install` (0x0C, nested PLF), `part_boot` (0x07),
  `part_partitions` (0x03, nested PLF). `/etc/passwd` 413 B; most `/etc` files are
  gzip entries whose plaintext is `name\0 + flags + unks + data`.
- Implemented as `fs.plf` in `NyaFsParrot`; corpus
  `private/vendor-raw/parrot-bebop2-4.7.1.plf`, tests `PlfTests`.
- Also checked: iCatch/Sunplus `SUNP BURN FILE` has a parser in
  `will127534/iCatch-fw-extraction` (`extract_fw.py`) but no public sample;
  Realtek RTL9210 `gdfw` files start `81 79 81 79` / `36 31 46 97`, not the
  `GDFW` magic, so the backlog entry is about another vendor.