# NyaFsDLink

D-Link router firmware reader (`dlink`, aliases `dir`, `d-link`).

The ftp.dlink.ru firmware family uses several containers:

| Variant | Start | Payload |
|---|---|---|
| `wrgg` | `wrgg..` signature + magic `0x20040220`/`0x20080321` | encrypted/opaque (OEM WRGG) |
| `HDR0` | `HDR0` + length | encrypted/opaque |
| `cr6b` | `cr6b` header | SquashFS rootfs (xz) |
| `uimage` | uImage named `DIR_...` | uImage kernel + SquashFS rootfs (xz) |

Modern images end with a D-Link RU signature: 16-byte MD5, `00 c0 ff ee`,
and usually a `DATAM<version>DATAM` marker.

The plugin exposes:
- `uimage`: `kernel` + `rootfs`;
- `cr6b`: `header` + `rootfs`;
- `wrgg`/`HDR0`: `header` + opaque `payload` (no rootfs without decryption).

Two additional D-Link containers are provided by the same assembly:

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

- WRGG and HDR0 OEM payloads are encrypted; no decryption keys/algorithm here.
- D-Link RU signatures are detected/described but not verified or regenerated.
- Writing is not supported (signed/encrypted updates).

Validated on real ftp.dlink.ru images: DIR-300A1, DIR-320, DIR-620C1,
DIR-825R, DIR-842E, DIR-878, DIR-X1860.
