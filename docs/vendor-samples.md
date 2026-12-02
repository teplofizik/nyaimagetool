# Vendor sample sources

Where to get real firmware images for the formats still on the backlog. Each
entry records what was actually tried, so the next session does not repeat the
search.

## Verified samples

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
  `ibdl`. The `ibdl` magic is still unidentified in public samples.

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

- No public sample located yet. Search hints: LXL is an OpenWrt-based router
  container, NB0 has no magic (extension/context only), TZAR needs the
  `7F A5 54 41` signature confirmed.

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
