# NyaFsBflt

uClinux bFLT (binary flat) executable reader (`image.bflt`, aliases `bflt`,
`uclinux`, `bflt-exec`).

The 64-byte big-endian header contains the magic `bFLT`, version, entry point,
text/data/bss bounds, stack size, relocation table and flags. With flag `0x4`
(all of `bFLT` after the header) is gzip-compressed; offsets still address the
uncompressed file including the header.

The plugin exposes:

| Child | Content |
|---|---|
| `text` | code segment (`entry` .. `data_start`) |
| `data` | initialised data (`data_start` .. `data_end`) |
| `relocations` | relocation table (`reloc_start`, `reloc_count` entries) |

Read options report version, entry, segment bounds, bss end, stack size,
relocation count, flags (`load-into-ram`, `got`, `gzip`, `gzdata`) and the
build date.

## Limitations

- Read-only.
- `gzdata`/XIP images (flag `0x8`) are detected but their compressed data and
  relocation segments are not decoded.
- Only whole files starting with `bFLT` are detected; executables embedded at
  an arbitrary offset inside a vendor container need that container's parser.

Validated on real Foscam FI8908W firmware (plain and gzip bFLT executables,
version 4) and synthetic fixtures.

## Samples

- Foscam FI8908W uClinux executables (plain and gzip) from the vendor firmware dumps (dose.0wnz.at). Tests: `BfltTests`.
