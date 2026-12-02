# Samsung TEEGRIS TZAR

`startup.tzar` is a flat archive of the TEEGRIS userspace (TEE libraries and
Trusted Applications) which the Linux `tzdev` driver deploys into the secure
world. Files are stored uncompressed and in order, so the whole archive can be
listed and extracted without any codec.

## Header (little-endian, 16 bytes)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x00 | u32 | magic `0x4154A57F` — bytes `7F A5 54 41` on disk |
| 0x04 | u32 | flags; `0x01000000` in the Exynos9820 sample (reported, not validated) |
| 0x08 | u32 | total archive size (equals the file size) |
| 0x0C | u32 | file count |

## Records

`file_count` records follow the header, back to back:

| Type | Meaning |
|------|---------|
| i32 | name length **including** the trailing NUL |
| i32 | data length in bytes |
| char[] | name (UTF-8, NUL-terminated) |
| byte[] | raw file data |

The records must consume the archive exactly: the sum of
`8 + name_len + data_len` plus the 16-byte header equals the total size.

Names are slash-separated paths. Some Samsung trees store a leading `/`
(`/bin/libtzld.so`); the reader normalizes it away. Trusted Applications use
GUID-like names, e.g. `bin/00000007-0007-0007-0707-070707070707` (ACSD) and
`bin/00000005-0005-0005-0505-050505050505` (TSS).

There are no timestamps, owners, modes, symlinks or xattrs in the format, so the
reader synthesizes directories with mode `0755` and files with `0644` (uid/gid
0).

## Example (`startup.tzar`, Exynos9820 / Galaxy S10 kernel tree)

```
magic       0x4154A57F
flags       0x01000000
total size  5 044 890
files       27
  bin/libtzld.so
  bin/libtzld64.so
  bin/arm/{libtzsl,libteesl,libmath,libpthread,libc++,libscrypto,
           libtee_debugsl,libdlmsl,libringbuf,libtui,librootcert}.so
  bin/aarch64/{same set}
  bin/00000007-0007-0007-0707-070707070707   (ACSD, TA loader, 78 536 B)
  bin/00000005-0005-0005-0505-050505050505   (TSS, 10 560 B)
  bin/root_task                              (99 080 B)
```

## References

- `astarasikov/unpack_startup_tzar.py` (Exynos9820 TEEGRIS unpack script):
  <https://gist.github.com/astarasikov/f47cb7f46b5193872f376fa0ea842e4b>
- Reverse-engineering notes:
  <https://allsoftwaresucks.blogspot.com/2019/05/reverse-engineering-samsung-exynos-9820.html>
- Real sample: `drivers/misc/tzdev/startup.tzar` in Samsung kernel source trees
  (e.g. `ravindu644/samsung_exynos9820_stock`).
