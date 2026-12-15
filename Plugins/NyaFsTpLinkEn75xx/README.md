# NyaFsTpLinkEn75xx

TP-Link / EcoNet EN75xx (TrendChip) DSL and GPON firmware — used by the
VC220-G3u, XC220-G3v and VX230v families.

## Plugin

- `image.tplink-en75xx` (aliases `en75xx`, `tplink-gpon`, `tplink-dsl`,
  `tplink-vx`, Priority 105)

The container starts with `03 00 00 03` and contains plaintext payloads:

- `boot` — first LZMA-alone stream (small boot stage);
- `kernel` — second LZMA-alone stream (Linux kernel);
- `rootfs` — SquashFS 4.0 root filesystem (LZMA-compressed blocks).

Payload offsets are found by validated anchors (LZMA props/dictionary/size and
the SquashFS 4.0 superblock), so the vendor header does not need to be decoded.
Read-only: the header/checksums are not rebuilt.

## Usage

```
inspect VX230v.bin
load.sub VX230v.bin rootfs
```

See `FORMAT.md`.

## Samples

- TP-Link ISP GPON/DSL images (VC220/XC220/VX230v) from TP-Link ISP support. Tests: `TpLinkEn75xxTests`.
