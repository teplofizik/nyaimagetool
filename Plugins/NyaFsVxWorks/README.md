# NyaFsVxWorks

Old TP-Link VxWorks routers (TL-WR543G and similar): firmware container plus the
VxWorks **MemFS** web-resource filesystem.

## Plugins

- `image.tplink-vxworks` (aliases `vxworks`, `vxworks-fw`,
  `tplink-vxworks-fw`, Priority 100) — a small vendor header followed by a
  zlib stream. The decompressed application is exposed as `application`, and the
  embedded MemFS as `memfs`; the raw header is exposed as `boot`.
- `fs.memfs` (aliases `owfs`, `ow2fs`, `vxworks-memfs`) — read-only MemFS:
  `OWOW...` magic (32 bytes), version, file count, 0x4C-byte entries
  (`name[0x40]`, size, offset, reserved), files at header-relative offsets.
- `image.linksys-vxworks` (aliases `wrt54g-vxworks`, `vxworks-linksys`,
  Priority 100) — Linksys WRT54G/GS v5-v6 "VxWorks Killer"/prep images: 0x200
  header, 8 primary + 8 trailing file descriptors, big-endian fields and an
  endian-neutral checksum. Primary files are exposed as `bootrom.bin`,
  `vxworks.bin`, `igwhtm.dat`, `langpak_en.dat` (unknown ids as `file_N.bin`).

Both are read-only. The Linksys image supports writing: an unchanged image is
passed through byte-for-byte, while modified/dropped files and the checksum are
rebuilt (`store out.bin all linksys-vxworks`).

## Usage

```
inspect wr543gv2-en-up.bin
load wr543gv2-en-up.bin
ls /rc_filesys/doc
```

See `FORMAT.md`.

## Samples

- Samples: TP-Link `wr543gv2-en-up.bin` and Linksys `vxworks_killer_g_v06.bin` (vendor downloads). Tests: `VxWorksTests`.
