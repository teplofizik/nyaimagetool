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

Both are read-only. The writer is not implemented: the vendor header contains
checksums and the VxWorks application is a single binary blob.

## Usage

```
inspect wr543gv2-en-up.bin
load wr543gv2-en-up.bin
ls /rc_filesys/doc
```

See `FORMAT.md`.
