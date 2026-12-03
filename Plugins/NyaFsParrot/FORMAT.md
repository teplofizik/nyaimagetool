# Parrot PLF

Firmware container for Parrot AR.Drone / Bebop / SkyController. Little-endian.

## Header (56 bytes in the Bebop 2 sample)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x00 | char[4] | magic `PLF!` |
| 0x04 | u32 | header version (13) |
| 0x08 | u32 | header size (56) |
| 0x0C | u32 | entry header size (20) |
| 0x10 | u32[5] | unknown (2, 0, 6, 0x79, 0x859493CF) |
| 0x24 | u32 | version major (4) |
| 0x28 | u32 | version minor (7) |
| 0x2C | u32 | version revision (1) |
| 0x30 | u32 | unknown |
| 0x34 | u32 | file size (25 278 808) |

## Entries

Each entry starts with a 20-byte header, followed by `size` bytes of payload and
padding to a 4-byte boundary:

| Type | Meaning |
|------|---------|
| u32 | section type |
| u32 | entry size |
| u32 | CRC32 (not verified) |
| u32 | unknown |
| u32 | uncompressed size |

Section types: `0x00` raw partition, `0x03` partitions/nested PLF, `0x07` boot,
`0x09` filesystem element, `0x0B` config, `0x0C` install (nested PLF).

### Type 0x09 (filesystem element)

`uncompressed_size == 0`:

```
char name[] (NUL)  u32 flags  u32 unk2  u32 unk3  data / symlink target
```

`uncompressed_size > 0`: the payload is a **gzip** stream whose content is the
same structure (name, flags, unks, data).

`flags >> 12`: `4` directory, `8` file, `0xA` symlink; `flags & 0xFFF` is the
mode. Symlinks store a NUL-terminated target instead of data.

## Sample (`bebop2_update.plf`, 4.7.1, 25 278 808 bytes)

```
1313 entries: 122 directories, 799 files (655 gzip + 144 raw), 388 symlinks
partitions: part_config (0x0B, 600 B), part_install (0x0C, 4 546 428 B, nested PLF),
            part_boot (0x07, 46 000 B), part_partitions (0x03, 3 661 552 B, nested PLF)
```

`etc/passwd` is a 413-byte raw file; `etc/init.d/rcS` and most of `/etc` are
gzip-compressed entries.

## References

- `InfectedPacket/vulture` `plf.bt` + `vulture.py` (MIT).
- Firmware downloads: `https://firmware.parrot.com/` (versions index at
  `https://firmware.parrot.com/Versions/index.html`).
