# NyaFsNovatek

Novatek camera firmware container (`BCL1`), used by older SJCAM SJ4000
(NT9665X/NT96660) and similar devices.

## Plugin

- `image.bcl1` (aliases `novatek`, `novatek-bcl1`) — header magic `BCL1`,
  big-endian `u16 checksum`, `u16 algorithm`, `u32 uncompressed size`,
  `u32 compressed size`; payload at 0x10 compressed with the Novatek "Mona LZ"
  algorithm. The decompressed stream is exposed as `firmware.bin`.

The decompressed payload typically contains firmware code and embedded JPEG/AVI
assets; those can be extracted with `extract`/`export` or the reference
`novatek_bcl1` scanner.

Read-only. Reference: https://github.com/keowu/sjcam
(`Reversing Scripts/Novatek もな BCL1 - Firmware Parser`).

## Usage

```
inspect SJCAM001.bin
layout export SJCAM001.bin firmware.yaml
```

The decompressed payload is written to `firmware.yaml.blobs/<sha256>`
(`layout export` cannot rebuild the container; BCL1 is read-only).

See `FORMAT.md`.

## Samples

- SJCAM `SJCAM001.bin` (BCL1) from https://github.com/keowu/sjcam. Tests: `SjcamsTests`.
