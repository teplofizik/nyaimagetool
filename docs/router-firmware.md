# Router firmware containers (2026-12 batch)

Additional router firmware readers added in the plugin assemblies. All are
read-only; vendor signatures/checksums are preserved or reported, not
regenerated unless noted.

## TP-Link safeloader (`image.tplink-safeloader`)

`NyaFsTpLinkFw` now handles the text-table factory format produced by OpenWrt
`firmware-utils/tplink-safeloader.c` (Archer C6/C7, CPE, ...).

```
0x0000  u32 BE image size (including preamble)
0x0004  MD5(salt + image[0x14..size])     salt = 7a2b15ed...
0x0014  0x1000 vendor block (0xFF padded)
0x1014  0x800 partition table:
        fwup-ptn <name> base 0xNNNNN size 0xNNNNN\t\r\n
0x1814  partition data; base offsets are relative to 0x1014
```

- Detection requires the MD5 match and a valid `fwup-ptn` table.
- Partitions are bounds-checked; `os-image` becomes `kernel`, `file-system`
  becomes `rootfs`; `partition-table`, `soft-version`, `support-list` and
  `extra-para` metadata are decoded into options and not exposed as children.
- `soft-version` decodes text (`soft_ver:1.9.1`) and the binary struct;
  `support-list` collects distinct `product_name:` values.
- Real validation: OpenWrt 23.05.5 `tplink_archer-c6-v2-squashfs-factory.bin`
  (MD5 ok, `soft_ver 1.9.1`, `os-image` @`0x2144` size `0x23aca5`,
  `file-system` @`0x23cde9` size `0x410004`, SquashFS `hsqs`).
- Aliases: `image.tplink-safeloader`, `tp-link-safeloader`, `safeloader`,
  `tplink-sfw` (Priority 108).

Custom/non-standard safeloader salts or the reversed `QNEW` preamble layout
are not implemented; the classic binary `image.tplink-fw` v1/v2/v3 reader is
unchanged.

## Buffalo (`image.buffalo`)

`NyaFsBuffalo` decodes the public OpenWrt `firmware-utils` `buffalo-tag` /
`buffalo-enc` containers:

```
tagged:    0xA0-byte tag (product, brand, versions, region, platform, len,
           data_len) + encrypted blob at 0xA0
encrypted: "start\0" / "asar1\0" blob at offset 0
blob:      magic(6) seed(1) product_len BE32 enc_product
           version_len BE32 enc_version data_len BE32 enc_data csum BE32
```

- The `"Buffalo"` key and 256-byte bcrypt-like stream are ported from
  `buffalo-lib.c`; all three layers (product, version, data) decrypt and the
  data checksum (`buffalo_csum`, initial value = data length) is verified.
- Decrypted payloads starting with a uImage and containing a later SquashFS
  are split into `kernel`/`rootfs`; otherwise `firmware` is exposed.
- Real validation: OpenWrt 23.05.5 Buffalo WZR factory image, tag
  `WZR-HP-AG300H` v1.99, checksum ok, uImage @0, SquashFS @`0x240000`.
- Aliases: `image.buffalo`, `buffalo`, `buffalo-tag`, `buffalo-enc`
  (Priority 108).

## DrayTek DrayBoot (`image.draytek-drayboot`)

`NyaFsDraytek` reads the OpenWrt `draytek-drayboot.c` format:

```
0x000  u32 BE total length
0x008  "rDkmfaaryTedecz"
0x100  payload
end-4  u32 BE ~sum(BE32 words before it)
```

- Validates total length, signature, 4-byte payload alignment and checksum.
- Exposes `payload`; if the payload contains a uImage and SquashFS, splits
  them into `kernel`/`rootfs`.
- Only synthetic validation is available (`DraytekTests`); no vendor sample in
  the corpus yet.
- Aliases: `image.draytek-drayboot`, `draytek`, `drayboot`,
  `draytek-fw`, `vigor` (Priority 108).

## Netgear/Sercomm ZIP (`image.sercomm-netgear`)

Some Netgear/Sercomm models (e.g. WNDR3700 v5) use `mksercommfw`:

```
0x000  "sErCoMm" (7), version [0,1,0,0]
0x00B  hwID ASCII[34]
0x02D  hwVer ASCII[10]
0x037  swVer BE32
0x03F  "sErCoMm" (7)
0x1FF  checksum byte (whole image sums to 0 mod 256)
0x200  ZIP archive
```

- The ZIP entry is usually a raw flash image ending in a 71-byte Sercomm
  footer. The plugin unzips it, locates the uImage (4-byte aligned) and
  SquashFS, and exposes `kernel`/`rootfs` (or `firmware`).
- Real validation: OpenWrt 23.05.5 WNDR3700 v5 factory image (`AYB`/`A001`,
  sw `0x1054`, ZIP `WNDR3700v5.bin`, uImage @`0x50000`, SquashFS @`0x300000`,
  footer 71 bytes).
- Aliases: `image.sercomm-netgear`, `sercomm-netgear`, `netgear-sercomm`,
  `netgear-zip` (Priority 112).
- The original Speedport/Sercomm AES stage-2 format (`image.sercomm`,
  type 1/type 2) is unchanged.

## D-Link HONEYBEE (`image.dlink`, variant `HONEYBEE`)

Newer D-Link factory images (OpenWrt DAP-1330 A1) use:

```
0x00  u32 LE header size (0x48)
0x10  "HONEYBEE-FIRMWARE-<model>"
0x30  variant/version string (e.g. OpenWrt-r24106)
0x40  "Default"
0x48  uImage kernel
...   SquashFS rootfs at the board-specific offset
end-4 de ad c0 de
```

`DLinkFirmware` detects the HONEYBEE header (magic, uImage after header,
`de ad c0 de` trailer) and exposes `kernel` and `rootfs`. Real validation:
OpenWrt 23.05.5 `dlink_dap-1330-a1-squashfs-factory.bin` (product
`HONEYBEE-FIRMWARE-DAP-1330`, SquashFS @`0x240048`).

## D-Link SEAMA kernel+rootfs split (`image.seama`)

Real OpenWrt D-Link SEAMA images (DIR-600 revB, DIR-629 A1) carry a LZMA kernel
blob followed by a raw SquashFS rootfs inside the record image. The SEAMA
plugin now scans for a validated SquashFS superblock and exposes `kernel` and
`rootfs` instead of one opaque `image`; signature-only records and single
images without a SquashFS remain unchanged.

## Generic uImage + trailing rootfs (`image.uimage-rootfs`)

`NyaFsUboot` gains a low-priority (10) generic composite plugin for raw legacy
uImage files with a trailing SquashFS rootfs (e.g. OpenWrt D-Link DIR-825 C1
factory image, custom uImage+SquashFS images without vendor trailer):

- Requires uImage magic/type, valid `ih_size`, and a later SquashFS superblock
  with a power-of-two block size.
- Exposes `kernel` (`[0, rootfs)`) and `rootfs`; vendor plugins at priority
  >=100 still win when they match.
- Real validation: OpenWrt 23.05.5 `dlink_dir-825-c1-squashfs-factory.bin`
  (rootfs @`0x240000`), synthetic uImage + built SquashFS in `UImageRootfsTests`.

## Netgear (`image.netgear`)

Public formats: CHK (`*#$^` header with board id, kernel/rootfs lengths and
CRC32 fields) and text IMG (`device:`/`version:`/`region:` header + optional
uImage + SquashFS). Read-only; checksums/signatures are not verified or
regenerated. See `Plugins/NyaFsNetgear/README.md` and references:
OpenWrt `firmware-utils/src/mkchkimg.c`; OpenWrt 23.05.5 WNDR3700/WNDR4700
factory IMG downloads; Netgear WNDR3700 V1.0.16.98 NA vendor IMG.

## Tenda (`image.tenda`)

`NyaFsTenda` handles three observed stock/hybrid layouts:

- **uImage + TRX** (`uimage-trx`, AC15): 64-byte legacy uImage header (valid
  header/data CRCs) followed by Broadcom `HDR0` TRX at 0x40. TRX offsets
  locate `kernel` (LZMA stream) and `rootfs` (SquashFS 4.0 XZ).
  Real sample: `US_AC15V1.0BR_V15.03.05.18_multi_TD01.bin`, kernel @`0x5c`,
  rootfs @`0x1c9d14` size `0x847528`; rootfs loads through the pipeline.
- **Realtek `cr6c`/`cs6c`** (AC10): 16-byte big-endian header (`magic`,
  load address, flash offset, image/payload length), kernel, then SquashFS
  4.0 rootfs located via a validated superblock (skips the `hsqsFAKE` dummy
  in hybrid builds). Real stock AC10 TFTP recovery image (`cr6c`, rootfs
  @`0x20bc12` size `0x530164`); OpenWrt AC10 hybrid factory image (`cs6c`,
  rootfs @`0x1b0284` size `0x398f60`, loads `/etc`).
- **Tenda trx2 uImage wrapper** (`uimage-cs6c`, AC10 webupgrade): 64-byte
  uImage-style header with marker `0x00030028` in the name area wrapping a
  `cs6c` payload (rootfs @`0x1b02c4`).

Limitation: AC10 stock SquashFS uses Tenda's custom XZ block header
(`Tenda\0` instead of standard XZ magic); the container/kernel/rootfs are
exposed, but the core SquashFS reader only decodes standard XZ, so listing
that stock rootfs fails. Links:
`https://github.com/SC0p30N3/Tenda-AC15-Firmware-V15.03.05.18`,
`https://github.com/ccsimplyspolit/tenda-ac10-v1-hybrid-openwrt`.
Tests: `TendaTests`.

## Totolink `.web` (`image.totolink`)

`NyaFsTotolink` recognizes:

- **userdata** wrapper: `u32 LE 0x400`, 32 ASCII hex MD5, product string
  `USERDATABIN-...` at `0x2C`;
- **COMPDS** transition package (`"COMPDS\0"`).

The payload contains a Realtek `cr6c`/`cs6c` kernel head and a SquashFS 4.0
rootfs. The plugin scans for a validated SquashFS superblock (`hsqs`,
power-of-two block size, `bytes_used`), finds the nearest valid
`cr6c`/`cs6c` before it, and exposes `kernel`, `rootfs` (sized by
`bytes_used`) and trailing `config`. Real N600R V5.3c.7222 `.web`
(`USERDATABIN-C8160R-1C`: kernel @`0x4804c`, rootfs @`0x163886` size
`0x1f0987`) and transition `.web` (`COMPDS`: kernel @`0x8000`, rootfs
@`0x12383a` size `0x1f447e`); N600R SquashFS (LZMA compression) loads
through the pipeline (`/etc` present). Source:
`https://github.com/vietanh910/firmware-totolink-n600r`. Tests:
`TotolinkTests`.

## D-Link legacy (`image.dlink-legacy`)

`NyaFsDLinkLegacyPlugin` (in the `NyaFsDLink` assembly, Priority 101) adds
opaque recognition/extraction for old D-Link firmware:

- Ubicom `fa32 0080` (DGL-4100/4300, DIR-628/635/855): header checksum
  @`0x0C`, image size @`0x18` equal to file size, body at `0x80`;
- `D-Link_W`/`D-Link_D`/`D-Link_T` raw code images;
- legacy signatures `bb 59/d9 ef f9`, `DLA50`, `MfbeGmz`, `MTS0`,
  `28 d3 c0 72`, `31 36 e7 78`;
- ARJ (`60 ea`) when `NML.ARJ`/`NML.MEM` is present.

Payloads are flat vendor code/containers without filesystems; they are exposed
as one opaque `payload` child. Real samples: DIR-628 and DGL-4100 `fa32` (1.5
MiB / 1 MiB), DI-704P `bb d9 ef f9`, DI-614+ ARJ. Links:
`https://support.d-link.ru/pub/Router/`; tests `DLinkLegacyTests`.

## BDCOM BDCO status

The `image.bdco` container (DI-1750/DI-2630/DI-3660) remains read-only with
the payload opaque; header fields, version tags (`1.3.1S`/`1.3.1L`), block
sizes and payload boundaries are validated and exposed. The payload codec is
still unreversed (see `Plugins/NyaFsDLink/BDCO.md`); the 2064-byte header block
is `256×8` bytes + `"system"` and looks like a static dictionary/hash table.
`tools/bdco_strings.py` extracts readable strings with gap tolerance.

## D-Link camera crypto (`image.dlink-mh01`, `image.dlink-r95`, `image.dlink-tlv`, `image.dlink-dap1610`)

Read-only decryptors ported from the public `devttys0/delink` (MIT) keys and
algorithms:

- `image.dlink-mh01` (aliases `dlink-mh01`, `mh01`): 0x41-byte `MH01` header
  (encrypted size LE32 @0x18, ASCII-hex IV @0x20..0x3F, OpenSSL `Salted__`
  ciphertext @0x41), AES-128-CBC with SHA-256 EVP_BytesToKey and 16 public
  passwords; decrypted payload starts with `MH01` -> `firmware`.
- `image.dlink-r95` (aliases `dlink-r95`, `r95`, `m95`, `r36`, `m36`): OpenSSL
  `Salted__` at offset 0 or 512, AES-256-CBC (SHA-256 EVP_BytesToKey) with 4
  public passwords; decrypted FDT (`D0 0D FE ED`) -> `dtb` (`ImageKind.Devtree`).
- `image.dlink-tlv` (aliases `dlink-tlv`, `tlv-enc`, `dlink-tlv-enc`): magic
  `64 80 19 40`, 0x74 header (model @4, board id @36, each 32-byte C string);
  key = lowercase hex HMAC-SHA1(board_id, model), AES-256-CBC with MD5
  EVP_BytesToKey -> `firmware`.
- `image.dlink-dap1610` (aliases `dlink-dap1610`, `dap-1610`, `dap1610`):
  OpenSSL `Salted__` AES-256-CBC (SHA-256 EVP_BytesToKey) with the public
  password; decrypted TAR (`ustar` @0x101) -> `firmware`. Priority 118 so
  `image.dlink-r95` (120) is tried first for the shared `Salted__` magic.
- `image.dlink-dlk-aes` (aliases `dlink-dlk-aes`, `dlk-aes`, `dlk-enc`,
  `dlink-dlk-old`, Priority 120): older encrypted `DLK` firmware with two
  0x50-byte headers (signature size @0x2C, second header block size @0x10 and
  payload size @0x2C), payload = blocks of 16-byte IV + AES-256-CBC/PKCS7
  encrypted with the 16 public MH01/delink ASCII keys -> `firmware`. Tried
  before `image.dlink-dlk` (DLK6, Priority 110).

Validation: synthetic OpenSSL round-trip tests (`DLinkCameraCryptoTests`,
5 tests) covering all MH01/R95 keys, offset 512, TLV keygen, DAP-1610 and
older encrypted DLK; no real vendor sample is available yet. Reference:
`devttys0/delink` (MIT).

## D-Link camera Vernam / Appro B2X / Alpha script wrappers

- `image.dlink-vernam` (aliases `dlink-vernam`, `dlink-camera-vernam`,
  `dcs-vernam`, `vernam-camera`, `decode-fw`, Priority 120): 16-byte header
  (`0xAA7EC55B`, machine code XOR; raw machine word 0 means default `0x2021`),
  16-bit keystream from three public tables + scramble + machine code;
  decoded data has 64-byte section headers (`0xA55A`, mtd/type/size/flash
  offset) followed by section data. Exposes `mtdN` children. Real DCS-2130
  V1.00.00 validates (machine `0x2021`, scramble `0x645C`, 4 sections:
  mtd0 env, mtd3 uImage kernel, mtd6/mtd7 JFFS2).
- `image.appro-b2x` (aliases `appro-b2x`, `b2x`, `dlink-b2x`, `dnr-202l`,
  Priority 118): rotating machine-code XOR (B2X) -> 16-byte `UPDATE_GLOBAL`
  + 32-byte `UPDATE_SECTION` entries (absolute shift, flash offset, size,
  filename) -> sections by filename. Known machine codes include DNR-202L
  `0x3300` and 14 Appro models. Synthetic round-trip only (no real sample).
- `image.alpha-fwscript` (aliases `alpha-fwscript`, `alphanetworks`,
  `dlink-camera-script`, `trendnet-camera-script`, Priority 119): shell-script
  preamble + `=== Firmware Boundary ===`, 0x400 skip; auto-detects
  `byteswap32` (MGZ/zImage: TV-IP572PI, DCS-942L/5211L/5222L A) and `invert`
  (CramFS present: DCS-5605/5635/3411/3430); exposes `firmware`. Real DCS-942L
  and DCS-5605 samples validated.
- `image.dlink-camera-flash` (aliases `dlink-camera-flash`, `dcs93x`,
  `spi-flash-image`, `dlink-spiflash`, Priority 120): full SPI flash image
  layouts — uImage-chain (8 MiB starting with `SPI Flash Image` uImage) and
  raw-bootloader (4 MiB raw U-Boot prefix, DCS-930L); a later LZMA kernel
  uImage (`Linux Kernel Image`, @0x50000) is decompressed, the LZMA-alone
  newc CPIO rootfs appended in the kernel is extracted, exposing
  `bootloader`, `kernel` and `rootfs`. Real DCS-930L V1.07, DCS-931L V1.15.01
  and DCS-933L V1.00_B14 validated (CPIO rootfs 7 319 552 / 16 190 976 /
  16 344 576 B).
- `image.tenvis-pk2` (aliases `tenvis-pk2`, `tenvis`, `pk2`, `tenvis-pack`,
  Priority 120): 28-byte PK2 header and 24-byte section headers (`FILE`/`CMD`);
  data XORed with `A1 83 24 78 B3 41 43 56`, MD5 verified; FILE entries exposed
  as children by path, CMD strings in options.
- `image.smtsec-fls` (aliases `smtsec-fls`, `smtsec`, `fls`, `sip-e200sta`,
  `smtpack`, Priority 120): 64-byte header/footer magic `0x12345678`, 256-byte
  entries `{filename[128], size, offset, padding}`; files exposed by path.
- `image.hisilicon-fls` (aliases `hisilicon-fls`, `hdvs`, `hdvs-fls`,
  `hisi-fls`, `flspack`, Priority 120): magic `0x53564448` (`HDVS`), 0x94-byte
  header, 0xFC-byte block headers (`name[32]`, `apptype[128]`, blksize,
  imagesize, zlib CRC32, imageNr, padding), images exposed by name and
  CRC-verified.
  All three validated by synthetic round-trip tests (`CameraContainerTests`),
  no real vendor samples yet.
- `image.dahua` (aliases `dahua`, `dahua-firmware`, `dahua-zip`, `dh`,
  Priority 120): Dahua camera/NVR firmware is a ZIP archive whose first two
  bytes are `DH` instead of `PK`; entries (uImage/SquashFS/CramFS/text) are
  exposed as children. Real `DH_SD-Eos_Eng_P_Stream3_V2.420.0000.4.R`
  validated (11 entries, kernel 3.4.35, U-Boot, SquashFS/CramFS detected).
  Reference: `BotoX/Dahua-Firmware-Mod-Kit` (`extract.py`).
- `image.hikvision` (aliases `hikvision`, `hikvision-firmware`, `hik`,
  `digicap`, `digicap-dav`, `hkws`, `hk20`, `hk30`, Priority 120): Hikvision
  `digicap.dav` firmware. Header XOR layer: 16-byte key
  `BA CD BC FE D6 CA DD D3 BA B9 A3 AB BF CB B5 BE`, byte index
  `(i + (i >> 4)) & 0xF`. HKWS = single XOR header with inline file table
  (name[32], offset u32, length u32, checksum u32; offsets relative to section
  start). HK20 = outer header (`02KH`, outer header length @8, section count
  @0x14) followed by sections at `outer-header`: nested `SWKH` sections (same
  file table, offsets relative to section start) or `03KH` HK30 (16-byte head,
  @8 encrypted table size, AES-256-ECB body; platform key derived from 32-byte
  public seed; file payloads AES-256-ECB with platform file key). Public seeds
  from `MatrixEditor/hiktools` (MIT, `fmod/{digicap,crypto,keys}.py`):
  `R6`, `hikpack_id2`, `E3S_h2`, `E3S_alt`. Files exposed as lazy windows for
  plain payloads and decrypted on demand for HK30; unknown platform keys yield
  metadata-only detection. Validated: synthetic HKWS/HK20+HKWS/HK20+HK30
  round-trip (`HikvisionTests`), real NP302 5.1.0 (25 files), K74 3.4.98
  (7 files), V3.4.96 (CramFS 15,015,936 B), NC512-LPR 5.4.5 (HK20+2×HKWS,
  6 files incl. LZMA `firmware.tar.gz`), NC212/NC214 (HK20/HK30, public key
  unavailable metadata-only).
- Public unpacker reference: <https://dose.0wnz.at/ipcams/> (`tenvis_pack.c`,
  `smtpack.c`, `decode_fw.c`, `appro_decrypt.c`/`appro_unpack.c`, `unp_fw_TV-IP572PI.sh`,
  `unp_fw_DCS-56x5.sh`). Tests: `DLinkCameraWrappersTests` (6 tests, real
  samples optional via corpus `private/vendor-raw/dcs2130-vernam.bin`,
  `dcs942l-alpha.bin`, `dcs5605-alpha.bin`).

## AVM FRITZ!Box uimg (`image.avm-uimg`)

Official FRITZ!Box `.image` updates are TAR archives containing
`./var/firmware-update.uimg`; the `.uimg` is a big-endian `VER3` container
header (252 bytes) with name/date, version 3, total size, partition count,
header/data CRC32 and 20 per-partition CRC/size/device arrays, followed by
partition payloads. `NyaFsAvm` verifies header/data CRC32 and exposes lazy
children `atom-kernel` (2), `atom-rootfs` (3), `arm-kernel` (8),
`arm-rootfs` (9), `gwfs` (10) or `part_<id>`. Official FRITZ!Box 6591 Cable
08.26 header: name `Intel_Unified_Image`, size `0x3aa2bfc`, 5 partitions
(FAT16, SquashFS, ARM kernel, SquashFS, TAR). `uimg` reference:
`https://github.com/kingfisher63/avm_uimg` (original
`https://bitbucket.org/fesc2000/uimg-tool`). AVM EVA images and signing are
not handled. Tests: `AvmTests`.
