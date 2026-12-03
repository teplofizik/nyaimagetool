# NyaFsInstar

INSTAR camera firmware: the old **BNEG** container (uClinux IP cameras such as
IN-2905 v2).

- `image.bneg` (aliases `bneg`, `instar`, `instar-bneg`) — read-only. Header
  holds the lengths of the two payloads:

```text
load Firmware_57_35_2_59.bin
ls /            # kernel, rootfs
load.sub <file> rootfs
ls /            # ROMFS root
```

In the IN-2905 v2 image the `kernel` child is a ZIP containing `linux.bin`
(a bFLT uClinux executable) and `rootfs` is a big-endian Linux ROMFS; the
archive/ROMFS plugins handle those once extracted.

The newer INSTAR cameras use a different `update.pkg` (ZIP-like) container.

See [FORMAT.md](FORMAT.md).

## Samples

- Downloads: `https://wiki.instar.com/en/Downloads/...`, direct files under `https://wiki.instar.com/dl/<MODEL>/` (e.g. `IN-2905/Firmware_57_35_2_59.bin`). Corpus sample: `private/vendor-raw/instar-in2905v2-57.35.2.59.bin`. Tests: `BnegTests`. Newer cameras use `update.pkg` (ZIP variant with `PK\x03\x07`), not implemented yet.
