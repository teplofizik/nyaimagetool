# Goldshell CPB/IUS firmware

`Plugins/NyaFsGoldshell` implements `image.goldshell` (aliases `goldshell`,
`cpb`, `ius`, `goldshell-cpb`, `goldshell-ius`; extensions `.cpb`, `.ius`;
read-only).

## CPB container

```
0x000  file name ASCII (e.g. firmware-MCB_V5_4.tgz), NUL padded to 0x80
0x080  u32 gzip stream size
0x200  gzip stream -> tar(firmware.ius, firmware.ius.sig)
       trailing vendor signature/trailer (287 / 1754 bytes observed)
```

`image.goldshell` unwraps the gzip tar and exposes `firmware.ius` (and its
signature) as children. `firmware.ius` is then parsed by the same plugin.

## IUS container

```
0x00  "+ius"
0x04  u32 version (2)
0x10  version string (e.g. "2.2.7\0\0\0")
0x1c  u32 section count
0x20  count * 16-byte records:
        u32 flags | (sector_offset & 0xFFFFFF)   section offset = low24 * 512
        u32 index
        u32 extra (0x40000 observed)
        u32 size (bytes)
```

Sections are recognised by their first bytes:

- `+isi` — 512-byte header, name at `+0x40`, payload at `+0x200` (e.g.
  `uboot0`); the plugin exposes the payload;
- legacy uImage `27 05 19 56` — type 2 `kernel`, type 3 `ramdisk`;
- `hsqs` / `sqsh` — SquashFS `rootfs.squashfs`;
- printable text (`items.start...`) — `boot.script`;
- anything else — `sectionN` (in MiniDOGE section 6 is a 32 MiB ext4 image).

All children are lazy `Image.Window` views with an empty `SourceName`, so the
regular pipeline detects uImage kernels, LZO/gzip cpio ramdisks, SquashFS and
ext4 automatically.

## Samples / validation

- Corpus: `private/vendor-raw/goldshell-minidoge.cpb` (2.2.7, 8 sections)
  and `goldshell-kabox.cpb` (2.2.9, 6 sections, SquashFS rootfs).
- `inspect` on both recursively reports `firmware.ius` → `uboot0`, `kernel`,
  `ramdisk`, `rootfs.squashfs` / ext4 section.
- Tests: `GoldshellTests` (synthetic `.ius`/`.cpb` and real samples).
- Source repository: <https://github.com/goldshellminer/firmware>.
- Read-only: signatures, CRC/header checks and trailers are reported but not
  verified or regenerated; partition table semantics of the raw `sectionN`
  blobs are not interpreted beyond generic filesystem detection.
