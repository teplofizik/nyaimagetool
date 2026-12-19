# D-Link firmware survey (support.d-link.ru)

Format inventory of `https://support.d-link.ru/pub/Router/`, gathered 2026-12 and
used to prioritise container work in `NyaFsDLink`.

Method: walk the model folders, keep only the `Firmware/` listings, then classify
each file with a `Range: bytes=0-65535` request (for LZMA containers a second,
larger range is fetched to locate the trailing SquashFS). Politeness baseline:
one request per second, no parallelism, listings cached. The script lives in
`tools/dlink_survey.py`.

Scope: **224 model folders, 372 firmware files**. 340 of them (91%) are handled
by existing plugins; the 13 `BDCO` files are identified and their header is parsed,
but the body codec is still unknown.

## Coverage

| Format | Files | Models | Status |
|---|---|---|---|
| `cr6b` header + SquashFS | 142 | DIR-300A/A1/C1/D1, DIR-300S, DIR-320A, DIR-615/A/GF/X/Z, DIR-620/620S/620_A/620_G, DIR-651, DIR-815/AC/R1, DIR-822/R1, DIR-825/AC/R4/R5/R7, DIR-830M, DIR-841/GF, DIR-842/R5/R7/V2/S2, DIR-850L, DIR-879, DIR-X1510 | `image.dlink` (`header` + `rootfs`) |
| uImage + SquashFS | 87 | DIR-1260, DIR-140L, DIR-2150, DIR-620S, … | `image.dlink` (`kernel` + `rootfs`) |
| ZIP | 39 | DI-1xx/3xx (2002–2006 models) | `archive.zip` (incl. `PK00PK\x03\x04` spanning marker) |
| TAR inside `.bin` | 22 | DIR-825_GF, DIR-X1530, DSA-2108S | `archive.tar`, `load` lists `uImage` + `rootfs` |
| SEAMA | 10 | DIR-412, DIR-516, DIR-645, DIR-816L, DIR-850L, DIR-860L, DIR-880L, DIR-890L | `image.seama` |
| `HDR0` | 6 | DIR-130, DIR-330, DIR-615_K, DIR-620, DIR-620_S | `image.dlink` / `image.trx` |
| `wrgg` | 5 | DIR-300, DIR-320, DIR-457U | `image.dlink` (rootfs when present) |
| LZMA kernel + raw SquashFS | 5 | DWR-953, DWR-956, DIR-400 | `image.dlink-rtl` |
| `wrgns01_` | 1 | DIR-685 | `image.dlink` (new) |
| `DLK6` sections | 7 | DIR-140L, DIR-506L, DIR-510L, DIR-640L, DWR-921 v2.01 | `image.dlink-dlk` (new) |
| `BDCO` | 13 | DI-1750, DI-2630, DI-3660 | `image.bdco` (container parsed, payload codec unknown) |
| `encrpted_img` | — | DIR-X1560/X1870/X4860/X5460 | `image.dlink-encrpted` (new, round-trip tested) |
| `encimg` | — | DIR-822/842, DIR-850L A1/B1, DAP-1665/2610, DIR-2610 | `image.dlink-encimg` (new, round-trip tested) |
| `MH01` (AES, cameras) | - | E15/E30/R12/R15/R18/M18/M30/M32/M60 | `image.dlink-mh01` (round-trip tested) |
| `R95`/`M95`/`R36`/`M36` | - | cameras | `image.dlink-r95` (round-trip tested) |
| TLV `64 80 19 40` | - | TLV models | `image.dlink-tlv` (round-trip tested) |
| `DAP-1610 B1` | - | access point | `image.dlink-dap1610` (round-trip tested) |
| `fa32 0080` | 8 | DGL-4100, DGL-4300, DIR-855, DIR-628, DIR-635 | not supported |
| `D-Link_W` / `D-Link_D` / `D-Link_T` | 8 | DI-704UP, DI-714P+, DI-724P+, DI-804HV, DI-808HV | `image.dlink-legacy` (opaque raw code) |
| legacy blobs | 19 | DI-514, DI-604/704/707, DI-614+, DI-774, DI-784, DI-LB604, DLB-1200, MTS_DIR-320, DIR-879 alpha | not supported |

Notes on the covered variants:

- `cr6b` rootfs offset is taken from the header; observed `0x05000000`,
  `0x06000000`, `0x0a000000` and `0x0c000000` (DIR-879). The plugin scans for a
  valid superblock instead of trusting a fixed offset.
- `wrgg` may carry a SquashFS 2.x rootfs (DIR-300A1: big-endian `sqsh`
  @`0x80080`, 1,819,244 bytes) or an encrypted OEM payload (DIR-320).
- `wrgns01_` (DIR-685) is `0xA0` header + boot code + little-endian SquashFS
  2.0 @`0x1400C0` (11,423,890 bytes).
- `DLK6` is a chain of sections, each a `0x50`-byte record followed by its
  payload; the sections tile the file exactly and nothing is encrypted:
  type `8` is the rootfs, type `4` the (vendor-compressed) kernel, type `5` a
  web/app SquashFS. Some payloads are wrapped in a further 16-byte record
  (`FF 04/05 24 2B`, timestamp, inner size, CRC32). Signature layout:
  `DLK6` + model/board code (e.g. `E3213001`), the section record carries the
  build timestamp at `0x1C`, payload size at `0x2C`, type at `0x46` and a
  `BH` + CRC32 block at `0x40`. DIR-506L/DWR-921 rootfs images are big-endian
  SquashFS 3.x with LZMA blocks.
- `.bin` TAR images (DIR-825GF, DIR-X1530, DSA-2108S) are ordinary tar archives
  whose first member is a `uImage`; `DSA-2108S` is the largest at ~32 MB.

## Newly supported containers

### `encrpted_img` — now supported

`image.dlink-encrpted` (aliases `dlink-encrpted`, `encrpted_img`, `encrpted-img`):
12-byte marker `encrpted_img` (vendor typo), ciphertext from `0x10`, payload split
into 128 KiB blocks, each AES-256-CBC with the same fixed key/IV, no padding; the
plaintext is a UBI volume and is exposed as `ubi`. Key/IV come from
`devttys0/delink` (MIT); the older `puzhuoliu` script ships without them. There is
no vendor sample in the corpus, so the plugin is validated by a round-trip test
(encrypt a UBI-shaped payload with the published key, then parse it back).

### `encimg` — now supported

`image.dlink-encimg` (aliases `dlink-encimg`, `encimg`): AES-256-CBC without
padding over the whole payload. Key and IV are derived from the image signature
and one of six `prog_board_fw` seeds (`encimg`'s `encrypt_xor`: seed byte ^
rolling counter ^ signature byte). Known signatures: DAP-1665, DIR-822, DIR-842,
DIR-850L A1/B1; DIR-2610 carries its signature as a C string at offset 0 and the
ciphertext starts at `0xA0`. Detection decrypts the first block and accepts the
result only if it starts with SEAMA, FDT or LZMA magic; the decrypted payload is
exposed as `firmware`. Validated by round-trip tests for DIR-842 and DIR-2610.

### `DLK6` — now supported

Was listed as unsupported before the `image.dlink-dlk` plugin; see the layout
notes above. The old analysis ("encrypted body") was wrong: the entropy ~8.0
came from LZMA-compressed SquashFS 3.x blocks in the rootfs, and the type-4
kernel section is an opaque vendor blob, not the whole image.

## Corpus samples

Kept in `F:\NYAFS\Images` (regression signatures in `golden.json`), all
`private/...` because they come from the vendor server:

| Sample | Format |
|---|---|
| `vendor-raw/cr6b_615s.bin` (DIR-615S 3.0.6) | `cr6b`, rootfs @`0x140000`, gzip |
| `vendor-raw/cr6b_620s.bin` (DIR-620S 3.0.5) | `cr6b`, rootfs @`0x1a0000`, xz |
| `vendor-raw/cr6b_830m.bin` (DIR-830M 4.0.3) | `cr6b`, rootfs @`0x260000`, xz |
| `vendor-raw/dir879-3.0.1.bin` | `cr6b` `0x0c000000`, rootfs @`0x1b0000` |
| `vendor-raw/dir1260-4.0.7.bin`, `dir2150-4.0.0.bin` | uImage + rootfs |
| `vendor-raw/dir825gf-4.0.2.bin` | `.bin` TAR (`uImage` + `rootfs`) |
| `vendor-raw/dwr956-4.0.1.bin`, `dwr953-4.0.1.bin`, `dir400.bin` | `image.dlink-rtl` |
| `vendor-raw/dwr921-4.0.2.bin` | `image.dlink-dwr921` |
| `router-quirks/dlink-dir685-wrgn/dir685.bin` | `wrgns01_` + SquashFS 2.0 |
| `router-quirks/dlink-dir300a1-wrgg/dir300a1.bin` | `wrgg19` + big-endian SquashFS 2.0 |
| `vendor-raw/dlk6-dir640l.bin`, `dlk6-dir140l.bin` | `DLK6`, 4 sections, gzip SquashFS 2.x |
| `vendor-raw/dlk6-dir506l.bin`, `dlk6-dir510l.bin`, `dlk6-dwr921-v201.bin` | `DLK6`, 3–4 sections, LZMA SquashFS 3.x |

## Not supported

### `BDCO` — DI-1750 / DI-2630 / DI-3660 (13 files)

`image.bdco` (aliases `bdco`, `dlink-bdco`, `bdcom`) parses the container and
exposes the compressed body verbatim as `payload`. The codec itself is still
unreversed.

```
0x000  "BDCO"
0x004  u32 BE version (1)
0x008  u32 BE 0x00006004   // compressed block size + 4
0x00C  u32 BE 0x00006000   // block size
0x010  u32 BE payload size // 0x5E7FC1 in the DI-2630 sample
0x014  u32 BE header size  // 0x840, payload always starts here
0x018  version tag, not a hash:
        F1 <minor> <patch> <release> <build...>
        F1 03 01 53 = "1.3.1S" (DI-2630), F1 03 01 4C = "1.3.1L" (DI-1750)
0x028  8 bytes zero
0x030  2064-byte block    // entropy ~7.1
0x840  payload            // entropy ~7.5
```

`headerSize + payloadSize` equals the file size exactly, so the framing is
fully understood and validated by the plugin.

What is known about the payload (DI-2630, 6,193,089 bytes):

- No gzip/xz/LZMA/lzo/LZ4/zstd/bzip2/ZIP/CPIO/TAR/SquashFS/CramFS/ROMFS/JFFS2/
  UBI magic anywhere, and no 16-byte repeating blocks (so not ECB/AES).
- Text is stored with raw literals: readable BDROS strings survive, but they are
  interrupted by short binary values, e.g. `Proce 00 00 ssor : MPC860T(R`,
  `System I 00 00 nitialization Fa 00 00 iled: insufficie 00 10 nt`. Some
  inserts replace characters (`memory av 10 E8 abl`) and some replace nothing,
  and the split points differ between DI-2630 and DI-1750 builds, so this is a
  compressor artefact rather than a fragmented string table.
- Standard decoders were tried and rejected at every plausible start offset
  (`0x30`, `0x40`, `0x840`, `0x841..0x850`): LZSS (all flag-bit orders, 8/16-bit
  flags, 8-16 bit offsets, 3-8 bit lengths, thresholds 0-3, ring and
  output-window variants), LZJB, LZNT1, LZ4 block, LZF, FastLZ 1/2, LZO1X,
  raw deflate, raw LZMA (all lc/lp/pb and 64 KiB-64 MiB dictionaries), bzip2.
  None produces a valid stream for more than a few hundred bytes.
- Entropy is ~7.4 overall but with clear structure: byte values that are
  multiples of 0x10 are ~35% more frequent than chance (pointers/offsets), the
  window around 0x580000 has an excess of 0x79, and some regions are dense
  bitmap/table data. That is consistent with a literal-preserving LZ77 variant
  with 1-3 byte match codes, but the bit-level grammar is still unknown.

`tools/bdco_strings.py` extracts the readable text (tolerating 1-3 byte gaps)
together with payload offsets, which is enough to recover version banners,
error messages and `Welcome to BDCOM!`-style strings from any BDCO image while
the codec work continues.

Samples: `private/vendor-raw/bdco-di2630.bin` (`di1750_2630_1.3.1S.bin`,
6,195,201 bytes) and `private/vendor-raw/bdco-di1750.bin`
(`bd3700-1.3.1L-full.bin`, 5,937,631 bytes).

Detailed codec notes, all rejected decoders and the next-step plan live in
[BDCO.md](BDCO.md).

### `D-Link_W` / `D-Link_D` / `D-Link_T` — DI-704UP, DI-714P+, DI-724P+, DI-804HV, DI-808HV

ASCII signature (`D-Link_W101`, `D-Link_D…`, `D-Link_T…`) + vendor header, then
raw ARM/MIPS code. No filesystem container, no compression.

### `fa32 0080` — DGL-4100/4300, DIR-855/628/635

`fa 32 00 80` + build date, `55 AA` boot signature at `0x80`, kernel gzip around
`0x4501`. Flat Ubicom/Atheros flash image; the gzip payload is discoverable by
hand but there is no container to model.

### Legacy blobs

`bb 59 ef f9` (DI-604/704/707), `DLA50` (DI-707P), `MfbeGmz` (DI-LB604,
obfuscated), `MTS0` (MTS_DIR-320 operator build), `28 d3 c0 72` (DIR-879 alpha),
`31 36 e7 78` (DLB-1200 loader), and ARJ archives starting with `60 EA` (DI-614+,
DI-774, DI-784: members `NML.ARJ`, `NML.MEM`). ARJ would need a real archive
decoder (LZSS + Huffman); the models are from 2003–2004.

## Public decryptors: implemented camera crypto

`devttys0/delink` (MIT, Rust) documents several D-Link camera crypto
containers with their keys. These are now implemented (read-only, synthetic
round-trip tests because no real vendor samples are in the corpus):

| Format | Plugin | Models | Scheme |
|---|---|---|---|
| `MH01` | `image.dlink-mh01` | E15/E30/R12/R15/R18/M18/M30/M32/M60 | AES-128-CBC, header IV, 16 public passwords -> `firmware` (`MH01...`) |
| `R95`/`M95`/`R36`/`M36` | `image.dlink-r95` | cameras | OpenSSL `Salted__` at 0 or 512 + 4 public passwords -> `dtb` |
| TLV `64 80 19 40` | `image.dlink-tlv` | D-Link TLV models | key = HMAC-SHA1(board id, model), OpenSSL MD5 KDF -> `firmware` |
| `DAP-1610 B1` | `image.dlink-dap1610` | access point | OpenSSL `Salted__` + public password -> TAR -> `firmware` |
| older `DLK` | `image.dlink-dlk-aes` | DIR-850L B1 and related models | two 0x50 `DLK` headers + per-block AES-256-CBC/PKCS7 with 16 public MH01 keys -> `firmware` |

The older `DLK` crypto plugin has Priority 120 and runs before the unencrypted
`DLK6` section container (`image.dlink-dlk`, Priority 110); `DLK6` images still
fall through to `image.dlink-dlk`. The DCS-8300LHV2 `Salted__` sample on
archive.org still does not decrypt with any public delink passphrase.

Camera-side formats (D-Link DCS/Trendnet TV-IP) are catalogued at
https://dose.0wnz.at/ipcams/. Implemented in this assembly:

| Format | Plugin | Models | Result |
|---|---|---|---|
| Vernam (`AA7EC55B`) | `image.dlink-vernam` | DCS-2130/2230/3710/3716/6511/6616/6815/6818/DVS-210/DVS-310, Eneo/Appro/Level1 | decrypted `mtdN` sections (real DCS-2130: env, uImage kernel, 2× JFFS2) |
| Appro B2X | `image.appro-b2x` | DNR-202L, Appro DMS/LC/NVR/PVR | decrypted sections by filename (synthetic round-trip) |
| Alpha script wrapper | `image.alpha-fwscript` | TV-IP572PI, DCS-942L/5211L/5222L A (`byteswap32`); DCS-5605/5635/3411/3430 (`invert` + CramFS) | transformed `firmware` (real DCS-942L/DCS-5605) |
| DCS-93x SPI flash | `image.dlink-camera-flash` | DCS-930/931/932/933L, Trendnet TV-IP551/651 | `bootloader`/`kernel` uImages + extracted `rootfs` CPIO (real DCS-930L raw U-Boot, DCS-931L/DCS-933L uImage chain) |
| Tenvis PK2 | `image.tenvis-pk2` | Tenvis GM812x/Hi351x/DM365 cameras | MD5-verified FILE/CMD sections (XOR table), synthetic round-trip |
| Smtsec FLS | `image.smtsec-fls` | SIP-E200STA HiSilicon cameras | 256-byte file table entries, synthetic round-trip |
| HiSilicon HDVS FLS | `image.hisilicon-fls` | HiSilicon HDVS cameras | 0x94 header + 0xFC block headers + CRC32 images, synthetic round-trip |
| Dahua DH+ZIP | `image.dahua` | Dahua IP cameras/NVRs (`DH_*` firmware) | `DH`-patched ZIP entries (uImage/SquashFS/CramFS), real DH_SD-Eos sample |
| Hikvision digicap | `image.hikvision` | Hikvision IP cameras/NVRs (`digicap.dav`) | HKWS XOR and HK20 nested HKWS sections; HK20/HK30 AES-256-ECB (public seeds); real NP302/K74/V3.4.96/NC512; NC212/NC214 metadata-only |

Other scripts on that page (`unp_fw_DCS-6111.sh`, `unp_fw_PXD-2018.sh`) only
extract gzip/uImage/UBIFS containers already handled by the core pipeline.

## References

- support.d-link.ru/pub/Router — all samples above.
- https://github.com/devttys0/delink — `encrpted_img`/`encimg`/`MH01`/`R95`/TLV/DAP-1610 decryptors with keys (MIT).
- https://github.com/0xricksanchez/dlink-decrypt — WRGG/HDR0/SHRS AES details.
- https://github.com/puzhuoliu/D-Link-firmware-unpack — `encrpted_img`, `shrs` scripts.
- https://dose.0wnz.at/ipcams/ — D-Link/Trendnet camera firmware formats and unpackers.
