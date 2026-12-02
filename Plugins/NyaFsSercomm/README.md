# NyaFsSercomm

Sercomm router firmware reader (`image.sercomm`, aliases `sercomm`, `speedport`).

Used by Sercomm-made consumer routers (Speedport W724V Type C, Speedport Entry 2,
Speedport Neo, Sercomm RV6699 and similar). Reference: `Psychotropos/sercomm_fwutils`
(MIT).

## Container

0xA0-byte header, then an AES-256-CBC encrypted "stage 2" image. Keys are
derived from header fields, there is no vendor secret.

### Type 1

| Offset | Field |
|---|---|
| `0x00` | 32 zero bytes |
| `0x20` | firmware version (ASCII, NUL padded) |
| `0x40` | IV (32 bytes, first 16 used) |
| `0x60` | 32 zero bytes |
| `0x80` | payload size (ASCII decimal) |
| `0xA0` | ciphertext |

`key = MD5(zeros32 + version) || MD5(size + version)`.

### Type 2

| Offset | Field |
|---|---|
| `0x00` | SHA-256 of `zeros32 + header[0x20..0xA0] + body` |
| `0x20` | firmware version |
| `0x40` | key factor (32 bytes) |
| `0x60` | IV (32 bytes) |
| `0x80` | payload size |
| `0xA0` | ciphertext |

`key = permute(hexdigest(MD5(MD5(factor + version) || MD5(fixed1 + version) ||
MD5(fixed2 + version))))`, where `hexdigest` replaces the leading zero of each
MD5 byte with a NUL byte (Sercomm quirk) and `permute` maps each byte through
`26aejsw37bfktx48chmuy59dipvz`.

## Stage 2

128-byte device header, SHA-256 of the body, then a **gzip** stream of records:

```
name[32]  size[32 ASCII]  version[32]  pad[32]  data[size]
```

Records end at the first empty name.

The plugin exposes every record as `name_version` (e.g. `kernel_rootfs_1.0`),
reports the container type, firmware version, payload size and digest status.
Read-only.

## Validation

Type 1 round-trip: a stage-2 image with two gzip records is encrypted with the
derived key and parsed back (fields, blocks and payloads compared). No vendor
image is in the corpus yet; the tested-image names listed by
`jte/sercomm_fwutils_new` are the next samples to fetch
(`firmware-speedport-w724v-typc-v09011603-06-010.img` and friends).
