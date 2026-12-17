# NyaFsTenda

Tenda router firmware reader (`image.tenda`, aliases `tenda`, `tenda-fw`,
`tenda-trx`, `cr6c`, `cs6c`, Priority 109). Read-only.

## Formats

| Container | Layout | Children |
|---|---|---|
| `uimage-trx` | 64-byte legacy uImage header + Broadcom TRX (`HDR0`) payload at 0x40 | `kernel`, `rootfs` |
| `cr6c` / `cs6c` | 16-byte big-endian Realtek header: magic, load address, flash offset, image/payload length + kernel + SquashFS | `kernel`, `rootfs` |
| `uimage-cr6c` / `uimage-cs6c` | 64-byte Tenda "trx2" uImage-style header (`ih_size`, marker `0x00030028` in the name area) wrapping a `cr6c`/`cs6c` payload | `kernel`, `rootfs` |

TRX offsets are relative to the `HDR0` header; the first non-SquashFS part is
`kernel` and a SquashFS part is `rootfs`. In `cr6c`/`cs6c` containers the
rootfs offset is found by validating a SquashFS 4.0 superblock (`hsqs`,
power-of-two block size, `bytes_used`), so dummy `hsqsFAKE` markers in
vendor/hybrid images are skipped.

## Sources / samples

- Tenda AC15 stock `US_AC15V1.0BR_V15.03.05.18_multi_TD01.bin`
  (uImage + TRX; kernel LZMA + standard XZ SquashFS), from
  https://github.com/SC0p30N3/Tenda-AC15-Firmware-V15.03.05.18
- Tenda AC10 V1.0 stock TFTP recovery image (`cr6c` kernel + custom-XZ
  SquashFS), and OpenWrt hybrid `factory.bin`/`webupgrade.bin` (`cs6c`,
  standard XZ SquashFS), from
  https://github.com/ccsimplyspolit/tenda-ac10-v1-hybrid-openwrt
  (reverse-engineering notes:
  `03_Reverse_Engineering_and_Forensic_Analysis/05_SPI_NOR_Flash_Layout_and_Tenda_SquashFS_XZ_RE.md`)

## Validation

- `NyaFsTests/TendaTests.cs`: synthetic `cr6c`, `cs6c` (with fake `hsqs`),
  uImage+TRX and uImage+`cs6c`; real AC15, AC10 hybrid factory/webupgrade and
  AC10 stock structural checks. Real AC15 and AC10 hybrid rootfs load through
  the pipeline (`/etc` present).

## Limitations

- AC10 stock rootfs uses Tenda's custom XZ block header (`Tenda\0` replacing
  the standard XZ magic); the container/kernel/rootfs are exposed, but the
  core SquashFS reader can only decompress standard XZ (so listing that
  stock rootfs fails until custom block decoding is added).
- Only the observed Tenda/Realtek layouts (`HDR0`, `cr6c`, `cs6c`) are
  recognized; other Tenda models/containers may differ.
