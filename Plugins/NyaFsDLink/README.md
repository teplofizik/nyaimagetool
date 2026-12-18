# NyaFsDLink

D-Link router firmware reader (`dlink`, aliases `dir`, `d-link`).

The ftp.dlink.ru firmware family uses several containers:

| Variant | Start | Payload |
|---|---|---|
| `wrgg` | `wrgg..` signature + magic `0x20040220`/`0x20080321` | SquashFS 2.x rootfs or encrypted/opaque (OEM WRGG) |
| `wrgn` | `wrgns01_...` signature (DIR-685) | boot code + SquashFS 2.x rootfs |
| `HDR0` | `HDR0` + length | encrypted/opaque |
| `cr6b` | `cr6b` header + rootfs offset (`0x05000000`/`0x06000000`/`0x0a000000`/`0x0c000000`) | SquashFS rootfs (xz) |
| `uimage` | uImage named `DIR_...` | uImage kernel + SquashFS rootfs (xz) |
| `honeybee` | `HONEYBEE-FIRMWARE-...` header (u32 LE header length, uImage after it, `de ad c0 de` trailer) | uImage kernel + SquashFS rootfs |

Modern images end with a D-Link RU signature: 16-byte MD5, `00 c0 ff ee`,
and usually a `DATAM<version>DATAM` marker.

SEAMA records whose image holds a raw SquashFS rootfs after a kernel blob
(for example OpenWrt DIR-600/DIR-629 factory images) are split into `kernel`
and `rootfs` children; plain single-image records remain `image`.

The plugin exposes:
- `uimage`: `kernel` + `rootfs`;
- `cr6b`: `header` + `rootfs`;
- `wrgg`/`wrgn`: `rootfs` when the embedded SquashFS is present;
- `HDR0` and rootfs-less `wrgg`: `header` + opaque `payload` (no rootfs without decryption).

SquashFS detection accepts 4.0 superblocks and the packed legacy 1.x/2.x
layout (DIR-300A1, DIR-685 carry 2.0 rootfs images, usually big-endian on
WRGG and little-endian on WRGN).

Two additional D-Link containers are provided by the same assembly:

- `image.dlink-dlk` (aliases `dlink-dlk`, `dlk6`, `dlk`) — `DLK6` section
  container (DIR-140L/506L/510L/640L, early DWR-921): `0x50`-byte records with
  the payload after them, sections tile the file, nothing is encrypted. Exposes
  `rootfs`, `kernel` (opaque vendor blob) and `squashfs`/`squashfs2` for the
  web/app partitions. Read-only.

- `image.dlink-encrpted` (aliases `dlink-encrpted`, `encrpted_img`) — DIR-X
  series `encrpted_img` container: fixed AES-256-CBC over 128 KiB blocks,
  decrypted payload is a UBI volume (`ubi`). Key/IV from `devttys0/delink`
  (MIT); validated by round-trip because no vendor sample is available.
- `image.dlink-encimg` (aliases `dlink-encimg`, `encimg`) — DIR-822/842,
  DIR-850L A1/B1, DAP-1665/2610, DIR-2610: AES-256-CBC with a key derived from
  the image signature and a vendor seed, exposes `firmware`. Round-trip tested.
- `image.dlink-mh01` (aliases `dlink-mh01`, `mh01`) — MH01 camera firmware
  (E15/E30/R12/R15/R18/M18/M30/M32/M60): 0x41 header with ASCII-hex IV,
  OpenSSL `Salted__` AES-128-CBC (SHA-256 EVP_BytesToKey) and 16 public delink
  passwords; decrypted payload starts with `MH01` and is exposed as `firmware`.
- `image.dlink-r95` (aliases `dlink-r95`, `r95`, `m95`, `r36`, `m36`) —
  R95/M95/R36/M36 camera firmware: OpenSSL `Salted__` at offset 0 or 512,
  AES-256-CBC (SHA-256 EVP_BytesToKey) with 4 public delink passwords; the
  decrypted DTB is exposed as `dtb`.
- `image.dlink-tlv` (aliases `dlink-tlv`, `tlv-enc`, `dlink-tlv-enc`) — TLV
  firmware (`64 80 19 40`): 0x74 header with model and board id, key =
  HMAC-SHA1(board_id, model) lowercase hex, AES-256-CBC (MD5 EVP_BytesToKey),
  decrypted payload exposed as `firmware`.
- `image.dlink-dap1610` (aliases `dlink-dap1610`, `dap-1610`, `dap1610`) —
  DAP-1610 B1: OpenSSL `Salted__` AES-256-CBC (SHA-256 EVP_BytesToKey) with
  the public delink password; decrypted TAR (`ustar` at 0x101) exposed as
  `firmware`.
- `image.dlink-dlk-aes` (aliases `dlink-dlk-aes`, `dlk-aes`, `dlk-enc`,
  `dlink-dlk-old`, Priority 120) — older encrypted DLK firmware: two 0x50-byte
  `DLK` headers (signature then block/payload sizes), payload is a sequence of
  16-byte IV + AES-256-CBC/PKCS7 blocks keyed by the public MH01/delink ASCII
  password strings; decrypted payload exposed as `firmware`. Distinct from the
  unencrypted `DLK6` container in `image.dlink-dlk`.
- `image.dlink-vernam` (aliases `dlink-vernam`, `dlink-camera-vernam`,
  `dcs-vernam`, `vernam-camera`, `decode-fw`, Priority 120) — D-Link/Eneo/
  Appro camera Vernam firmware (DCS-2130/2230/3710/3716/6511/6616/6815/6818/
  DVS-210/DVS-310): 16-byte `0xAA7EC55B` header with machine-code XOR and
  3-table keystream; decoded 64-byte MTD section headers (`0xA55A`) expose
  `mtdN` children. Real validation: DCS-2130 V1.00.00 (4 MTD sections:
  U-Boot env, uImage kernel, two JFFS2 filesystems).
- `image.appro-b2x` (aliases `appro-b2x`, `b2x`, `dlink-b2x`, `dnr-202l`,
  Priority 118) — Appro/D-Link B2X firmware (DNR-202L, Appro DMS/LC/NVR/PVR):
  rotating machine-code XOR stream decrypts to `UPDATE_GLOBAL` + 32-byte
  `UPDATE_SECTION` entries; sections exposed by stored file name.
- `image.alpha-fwscript` (aliases `alpha-fwscript`, `alphanetworks`,
  `dlink-camera-script`, `trendnet-camera-script`, Priority 119) — Alpha
  Networks/D-Link/Trendnet camera script wrapper (`=== Firmware Boundary ===`
  + 0x400 skip); auto-detects `byteswap32` (TV-IP572PI, DCS-942L/5211L/5222L
  A) vs byte-inverted CramFS payloads (DCS-5605/5635/3411/3430), child
  `firmware`.
- `image.dlink-camera-flash` (aliases `dlink-camera-flash`, `dcs93x`,
  `spi-flash-image`, `dlink-spiflash`, Priority 120) — D-Link DCS-93x /
  Trendnet TV-IP55x/65x SPI flash image: boot U-Boot (uImage `SPI Flash Image`
  for DCS-931L/932L/933L or raw U-Boot prefix for DCS-930L) + LZMA kernel
  uImage + LZMA newc CPIO rootfs appended inside the decompressed kernel;
  exposes `bootloader`, `kernel` and `rootfs` (CPIO). Real DCS-933L V1.00_B14,
  DCS-931L V1.15.01 and DCS-930L V1.07 validated (rootfs 16 344 576 / 16 190 976 /
  7 319 552 bytes).
- `image.tenvis-pk2` (aliases `tenvis-pk2`, `tenvis`, `pk2`, `tenvis-pack`,
  Priority 120) — Tenvis camera firmware PK2 container (`PK2\0`, camera type,
  creation, version, section count; `FILE` sections with XOR-obfuscated data
  and MD5, `CMD` sections): FILE sections exposed by stored paths, CMD
  commands in options.
- `image.smtsec-fls` (aliases `smtsec-fls`, `smtsec`, `fls`, `sip-e200sta`,
  `smtpack`, Priority 120) — Smtsec HiSilicon camera FLS container
  (`0x12345678` header/footer, 256-byte file table entries): entries exposed
  by stored names.
- `image.hisilicon-fls` (aliases `hisilicon-fls`, `hdvs`, `hdvs-fls`,
  `hisi-fls`, `flspack`, Priority 120) — HiSilicon HDVS camera FLS container
  (`HDVS` magic `0x53564448`, 0x94-byte header, 0xFC-byte block headers with
  name/apptype/sizes/zlib CRC32): images exposed by name and CRC-verified.
- `image.dahua` (aliases `dahua`, `dahua-firmware`, `dahua-zip`, `dh`,
  Priority 120) — Dahua IP camera/NVR firmware (`DH` + regular ZIP local
  header; patch first two bytes to `PK` and read entries): exposes `hwid`,
  `Install`, `kernel.img`, `dhboot.bin.img`, `romfs-x.squashfs.img`,
  `user-x.squashfs.img`, `web-x.squashfs.img`, etc. Real DH_SD-Eos V2.420
  sample validated (kernel 3.4.35, U-Boot, SquashFS/CramFS images detected).
- `image.hikvision` (aliases `hikvision`, `hikvision-firmware`, `hik`,
  `digicap`, `digicap-dav`, `hkws`, `hk20`, `hk30`, Priority 120) — Hikvision
  `digicap.dav` camera/NVR firmware: older HKWS (single 16-byte XOR layer,
  inline file table, offsets relative to header) and HK20 (outer header plus
  nested XOR'd HKWS sections; HK30 AES-256-ECB platform seeds from public
  `MatrixEditor/hiktools`, MIT). Exposes files as children (plain files as
  lazy windows, AES-256-ECB payloads decrypted on demand); unrecognized HK30
  platform keys are detected metadata-only. Real samples: HKWS NP302 5.1.0
  (25 files), K74 3.4.98 (7 files), V3.4.96 (CramFS), HK20+HKWS NC512-LPR
  5.4.5 (2 sections / 6 files) and HK20+HK30 NC212/NC214 (public key
  unavailable, metadata-only).
  These camera/DLK crypto plugins are based on public `dose.0wnz.at/ipcams`
  unpackers and `devttys0/delink` (MIT) and validated by synthetic round-trip
  tests (`DLinkCameraCryptoTests`, `DLinkCameraWrappersTests`,
  `CameraContainerTests`, `HikvisionTests`); real samples: DCS-2130 Vernam, DCS-942L
  (byteswap32), DCS-5605 (invert), DCS-930L/931L/933L flash images.
- `image.bdco` (aliases `bdco`, `bdcom`) — BDCOM build for DI-1750/DI-2630/
  DI-3660: big-endian header with payload/header sizes and a `1.3.1S` style
  version tag, the vendor-compressed body is exposed as `payload`. The codec is
  not reversed yet; `tools/bdco_strings.py` recovers readable strings from it.
  Codec notes and dead ends: [BDCO.md](BDCO.md).
- `image.seama` (aliases `seama`, `dlink-seama`) — SEAMA records
  (`5E A3 A4 17`): metadata + MD5 + image; a file may contain a
  signature-only record followed by the real image. Each image is exposed as
  `image`, `image2`, ... for recursive detection (LZMA/uImage/SquashFS).
  Real sample: DIR-600 revB firmware (LZMA image, 3,653,664 bytes).
- `image.dlink-fpkg` (aliases `fpkg`) — FPKG archive (`FPKG`): container name
  and named file entries (`regular`/`checksum`/`signature` types), each file
  exposed as a child. Real sample: `test.pkg` (`DFL-TEST`,
  apple/banana/cherry).

## Limitations

- HDR0 OEM payloads are encrypted; no decryption keys/algorithm here.
- D-Link RU signatures are detected/described but not verified or regenerated.
- Writing is not supported (signed/encrypted updates).

Validated on real ftp.dlink.ru images: DIR-300A1, DIR-320, DIR-620C1,
DIR-685, DIR-825R, DIR-842E, DIR-878, DIR-X1860, DIR-140L, DIR-506L,
DIR-510L, DIR-640L, DWR-921 v2.01.

### Legacy opaque formats (`image.dlink-legacy`)

A separate composite plugin in this assembly (`image.dlink-legacy`, aliases
`dlink-legacy`, `dlink-fa32`, `fa32`, `ubicom`, Priority 101) recognizes
legacy D-Link containers and exposes their payload verbatim (read-only):

- **Ubicom `fa32 0080`** (`fa32`): 0x80-byte header (`u32 BE checksum @0x0C`,
  `u32 BE image size @0x18` == file size), then the flat Ubicom firmware body.
  Validated on real DIR-628 (`DIR628A2_FW124RUB10Beta.bin`, 1.5 MiB) and
  DGL-4100 (`dgl4100_firmware_18.bin`, 1 MiB). The body is
  vendor-compressed/encrypted Ubicom code; no filesystem is present.
- **`D-Link_W` / `D-Link_D` / `D-Link_T`** signed raw ARM/MIPS code images.
- **Legacy signatures**: `bb 59/d9 ef f9` (DI-604/704/707), `DLA50`,
  `MfbeGmz`, `MTS0`, `28 d3 c0 72`, `31 36 e7 78`.
- **ARJ-wrapped old images** (`60 ea`, only when `NML.ARJ`/`NML.MEM` is
  present; e.g. DI-614+).

Samples/links: `https://support.d-link.ru/pub/Router/` (DIR-628, DIR-635,
DIR-855, DGL-4100, DGL-4300, DI-704P, DI-614+); tests `DLinkLegacyTests`.

## Survey

[SURVEY.md](SURVEY.md) holds the full format inventory of
`support.d-link.ru/pub/Router` (224 model folders, 372 files, 86% covered), the
exact layouts of the still-unsupported containers (`BDCO` for
DI-1750/DI-2630/DI-3660, `DLK6` for DIR-140L/640L/506L/510L, the old
`D-Link_W/D/T` and `fa32` blobs) and the reference links, including the
`encrpted_img` container whose public decryptor ships without its AES key.

The inventory is reproducible with `tools/dlink_survey.py` (listings plus 64 KiB
`Range` requests, one request per second).

## Samples

- D-Link firmware server `support.d-link.ru/pub/Router` (survey in `SURVEY.md`); reference keys/formats: https://github.com/devttys0/delink and https://dose.0wnz.at/ipcams/. Corpus: `private/vendor-raw/dlk6-*`, `bdco-*`; tests: `DLinkTests`, `DlkTests`, `BdcoTests`, `DLinkSeamaFpkgTests`, `DLinkCameraCryptoTests`.
