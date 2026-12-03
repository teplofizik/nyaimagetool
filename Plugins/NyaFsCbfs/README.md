# NyaFsCbfs

coreboot CBFS (Coreboot File System) reader (`fs.cbfs`, aliases `cbfs`,
`coreboot`, `coreboot-cbfs`).

A CBFS ROM is a sequence of components, each starting with the `LARCHIVE`
magic:

| Offset | Field |
|---|---|
| 0x00 | `LARCHIVE` |
| 0x08 | data length (BE) |
| 0x0C | component type (BE) |
| 0x10 | checksum (BE) |
| 0x14 | name offset from the component start (BE) |
| 0x18 | NUL-terminated name, then data |

Components are padded to the ROM alignment. The `cbfs_master_header` component
starts with `ORBC` and provides the ROM size, bootblock size and alignment
(usually 64). Paths with `/` (for example `fallback/payload`) are presented as
directories, and the `bootblock` component is listed alongside them.

Read-only. Components with type `0xFFFFFFFF` (deleted files / free space) are
skipped so that erased `0xFF` regions are not exposed as files. Checksums and
signatures are not verified or regenerated.

Validated on the libreboot 20241206 `x200_4mb` SeaBIOS ROM (4 MiB, 26
components including `fallback/romstage`, `fallback/ramstage`,
`fallback/payload` and `bootblock`) and on synthetic fixtures.

## Samples

- Libreboot 20241206 x200_4mb ROM: https://libreboot.org/download.html. Tests: `CbfsTests`.
