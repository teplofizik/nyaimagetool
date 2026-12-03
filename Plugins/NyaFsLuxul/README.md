# NyaFsLuxul

Luxul router firmware reader (`image.lxl`, aliases `lxl`, `luxul`, `LXL#`).

Format produced by OpenWrt `firmware-utils/lxlfw.c`:

```
0x00  "LXL#"
0x04  u32 version (0..3)
0x08  u32 header length (12 / 32 / 36 / 44)
0x0C  v1+: u32 flags (bit 0 = Luxul), char board[16]
0x20  v2+: u8 release[4]
0x24  v3+: u32 blobs offset, u32 blobs length
```

The firmware image (uImage + SquashFS) starts at the header length and ends at
the blob area (v3) or EOF. The blob area holds `D#` records:

```
"D#"  u16 type  u32 length  data[length]
```

Type 1 is the certificate, type 2 the signature.

The plugin exposes `image` plus `certificate`/`signature`/`blobN` children as
lazy windows, reports version, header size, flags, board, release and payload
size. Read-only.

Validated with synthetic v1/v3 fixtures (payload + certificate + signature);
no vendor image is in the corpus yet — Luxul support downloads are the next
target.

## Samples

- Spec: https://github.com/openwrt/firmware-utils (`src/lxlfw.c`). No public LXL download found - synthetic v1/v3 fixtures in `NyaFsTests/LxlTests.cs`.
