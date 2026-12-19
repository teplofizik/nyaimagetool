# NyaFsNovatek

Novatek camera firmware container (`BCL1`), used by older SJCAM SJ4000
(NT9665X/NT96660) and similar devices.

## Plugin

- `image.bcl1` (aliases `novatek`, `novatek-bcl1`) — header magic `BCL1`,
  big-endian `u16 checksum`, `u16 algorithm`, `u32 uncompressed size`,
  `u32 compressed size`; payload at 0x10 compressed with the Novatek "Mona LZ"
  algorithm. The decompressed stream is exposed as `firmware.bin`.
- `image.nvtpack` (aliases `novatek-nvtpack`, `nvtpack`, `novatek-fw`,
  `nvt-fw`) — Novatek `NVTPACK_FW_HDR2` container used by Viofo A119 V3 /
  A329S and 70mai A810S dashcams: GUID header, partition table at 0x80,
  Novatek 16-bit file checksum, CKSM-wrapped partitions (header stripped so
  `UBI#` / `BCL1` payloads detect recursively), lazy children `part<id>.bin`.
  See `docs/dashcams.md`. Tests: `NvtPackTests`.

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
