# NyaFsBuffalo

Buffalo router firmware reader (`image.buffalo`, aliases `buffalo`,
`buffalo-tag`, `buffalo-enc`).

Two container shapes are recognized:

1. **Tagged** (`buffalo-tag`): 0xA0-byte tag header with product, brand,
   versions, region/language/platform, `len`, `data_len` and CRC, followed by
   an encrypted blob.
2. **Bare encrypted** (`buffalo-enc`): `start\0` or `asar1\0` blob at offset 0.

The blob layout is the public OpenWrt `firmware-utils` `buffalo-enc.c` /
`buffalo-lib.c` format:

```
"start\0" | seed u8 | product_len BE32 | encrypted product
version_len BE32 | encrypted version | data_len BE32 | encrypted data
checksum BE32 | 0..4 zero pad bytes
```

Decryption uses the published `"Buffalo"` key and the 256-byte bcrypt-like
stream cipher (no vendor secret); the trailing checksum is verified. The
decrypted payload is usually a raw flash image with a uImage kernel at the
start and a SquashFS rootfs later: the plugin exposes `kernel` and `rootfs`
children, or `firmware` when no split is possible.

Read-only. Data is decrypted in memory; the tag CRC is reported but the
writer is not implemented.

## Validation

- Synthetic tagged and bare containers (product/version decrypt, checksum
  validation, tamper rejection, uImage + SquashFS split).
- Real OpenWrt 23.05.5 Buffalo WZR factory image (WZR-HP-AG300H tag, uImage
  @0, SquashFS @`0x240000`).

Reference: https://github.com/openwrt/firmware-utils (`buffalo-enc.c`,
`buffalo-lib.c`, `buffalo-tag.c`). Tests: `BuffaloTests`.
