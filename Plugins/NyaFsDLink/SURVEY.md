# D-Link firmware survey (support.d-link.ru)

Format inventory of `https://support.d-link.ru/pub/Router/`, gathered 2026-12 and
used to prioritise container work in `NyaFsDLink`.

Method: walk the model folders, keep only the `Firmware/` listings, then classify
each file with a `Range: bytes=0-65535` request (for LZMA containers a second,
larger range is fetched to locate the trailing SquashFS). Politeness baseline:
one request per second, no parallelism, listings cached. The script lives in
`tools/dlink_survey.py`.

Scope: **224 model folders, 372 firmware files**. 320 of them (86%) are handled
by existing plugins.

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
| `BDCO` | 13 | DI-1750, DI-2630, DI-3660 | not supported |
| `DLK6` | 7 | DIR-140L, DIR-640L, DIR-506L, DIR-510L, DWR-921 ≤ 2.01 | not supported (encrypted body) |
| `fa32 0080` | 8 | DGL-4100, DGL-4300, DIR-855, DIR-628, DIR-635 | not supported |
| `D-Link_W` / `D-Link_D` / `D-Link_T` | 8 | DI-704UP, DI-714P+, DI-724P+, DI-804HV, DI-808HV | not supported |
| legacy blobs | 19 | DI-514, DI-604/704/707, DI-614+, DI-774, DI-784, DI-LB604, DLB-1200, MTS_DIR-320, DIR-879 alpha | not supported |

Notes on the covered variants:

- `cr6b` rootfs offset is taken from the header; observed `0x05000000`,
  `0x06000000`, `0x0a000000` and `0x0c000000` (DIR-879). The plugin scans for a
  valid superblock instead of trusting a fixed offset.
- `wrgg` may carry a SquashFS 2.x rootfs (DIR-300A1: big-endian `sqsh`
  @`0x80080`, 1,819,244 bytes) or an encrypted OEM payload (DIR-320).
- `wrgns01_` (DIR-685) is `0xA0` header + boot code + little-endian SquashFS
  2.0 @`0x1400C0` (11,423,890 bytes).
- `.bin` TAR images (DIR-825GF, DIR-X1530, DSA-2108S) are ordinary tar archives
  whose first member is a `uImage`; `DSA-2108S` is the largest at ~32 MB.

## Corpus samples

Kept in `F:\TEMP\Images` (regression signatures in `golden.json`), all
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

## Not supported

### `BDCO` — DI-1750 / DI-2630 / DI-3660 (13 files)

```
0x000  "BDCO"
0x004  u32  version (1)
0x008  u32  0x00006004   // block size + 4?
0x00C  u32  0x00006000   // block size
0x010  u32  payload size // 0x5E7FC1 in the DI-2630 sample
0x014  u32  header size  // 0x840, payload always starts here
0x018  16 bytes          // digest of the unpacked image (not the payload MD5)
0x028  8 bytes zero
0x030  2064-byte block   // entropy ~7.1
0x840  payload           // entropy ~7.5
```

`headerSize + payloadSize` equals the file size exactly, so the framing is
understood, but the payload is compressed by a vendor tool: no gzip/xz/LZMA/LZO/
zstd/ZIP/CPIO/SquashFS/CramFS/ROMFS magic anywhere, no 16-byte repeating blocks
(not ECB), while the tail still contains plaintext BDROS strings (`ISDN`, `DTMF`,
`ROUTER_TYPE_3700`) mixed with code. That looks like an LZSS/Huffman-style codec
applied to part of the image; decoding it needs either the vendor tool or a much
deeper RE pass. Sample: `di1750_2630_1.3.1S.bin` (6,195,201 bytes).

### `DLK6` — DIR-140L / DIR-640L / DIR-506L / DIR-510L, DWR-921 ≤ 2.01 (7 files)

```
0x00  "DLK6" + 8-char code   // "E3213001" (DIR-640L), "E2114001" (DIR-506L)
0x0C  u16, u16               // 0x118D style build id
0x1A  u16 0x0001
0x1C  u32 unix time          // 0x07F6BE41 = 2012-05-04
0x20  size fields
0x40  "BH" record            // type + CRC32 + lengths + the same timestamp
0x60  hsqs SquashFS          // readable web UI (DIR-640L)
```

The web-UI SquashFS at `0x60` is a normal 4.0 image (DIR-640L: 227 inodes,
128 KiB blocks, gzip, `bytes_used` 474,717) and lists `/htdocs`, `/web`, … The
kernel/rootfs area after it is entropy 8.0 with no magic — encrypted. DIR-506L
has no plaintext SquashFS at all. A partial plugin could expose `webui`, but it
does not open the firmware.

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

### `encrpted_img`

A D-Link container not present in this server tree but documented publicly:
16-byte magic, then AES-256-CBC applied to a 256-byte prefix of every 128 KiB
block; the published reference script ships with the key replaced by `XXX`
(https://github.com/puzhuoliu/D-Link-firmware-unpack). Not implementable from
public sources; left unimplemented on purpose.

## References

- support.d-link.ru/pub/Router — all samples above.
- https://github.com/0xricksanchez/dlink-decrypt — WRGG/HDR0/SHRS AES details.
- https://github.com/puzhuoliu/D-Link-firmware-unpack — `encrpted_img`, `shrs`.
- OpenWrt `zyimage.c` / `mktplinkfw` were used earlier for other vendors; D-Link
  RU signatures (`00 c0 ff ee` + `DATAM<ver>DATAM`) stay unverified.
