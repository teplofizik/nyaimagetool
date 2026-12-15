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

## `update.pkg` (newer cameras)

`archive.instar-pkg` opens the newer `update.pkg`: a ZIP whose structure signatures are
permuted (`PK\x03\x07` local, `PK\x01\x08` central, `PK\x05\x09` EOCD) and which has a
128-byte vendor trailer after the EOCD. The plugin walks the real structures, restores the
standard signatures in a copy, drops the trailer and reuses the ZIP reader.

```text
archive list update.pkg
archive load update.pkg mnt/mtd/ipc/ipc_server out.bin
```


See [FORMAT.md](FORMAT.md).

## Samples

- Downloads: `https://wiki.instar.com/en/Downloads/...`, direct files under `https://wiki.instar.com/dl/<MODEL>/` (e.g. `IN-2905/Firmware_57_35_2_59.bin`). Corpus sample: `private/vendor-raw/instar-in2905v2-57.35.2.59.bin`. Tests: `BnegTests`. Newer cameras: `update.pkg` is handled by `archive.instar-pkg`; corpus
  `private/vendor-raw/instar-in8015-update.pkg`. Tests: `InstarPkgTests`.
