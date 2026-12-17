# NyaFsTrx

Broadcom TRX router firmware reader (`trx`, aliases `broadcom`, `hdr0`).

TRX is the `HDR0` container used by ASUS, Linksys, Netgear and many other
Broadcom/MIPS routers. The header is 28 bytes (little-endian):

| Offset | Field |
|---|---|
| `0x00` | magic `HDR0` |
| `0x04` | total length |
| `0x08` | CRC32 |
| `0x0C` | flags (u16) + version (u16) |
| `0x10` | offset[0] |
| `0x14` | offset[1] |
| `0x18` | offset[2] |

Each non-zero offset starts a partition; it ends at the next offset or at the
total length. Parts are classified by magic: compressed kernel/uImage/DTB as
`kernel`, SquashFS/CramFS/ROMFS as `rootfs`, everything else as `partN`.

The plugin exposes the parts as Unknown children so the regular pipeline can
detect the kernel and rootfs.

## Limitations

- Read-only; ASUS/Netgear may append vendor footers/signatures.
- The same `HDR0` magic is used by D-Link. This plugin has priority 110, so it
  wins over `NyaFsDLink` when the image is a valid TRX (which D-Link HDR0 is).
- SquashFS 3.x big-endian LZMA magic (`qshs`/`shsq`, used by DD-WRT) is
  classified as `rootfs` in addition to `hsqs`/`sqsh`.
- Validated on OpenWrt `bcm47xx/generic` `standard-squashfs.trx`
  (kernel @0x1c, rootfs SquashFS @0x226c00).

## Samples

- Broadcom TRX: OpenWrt bcm47xx `standard-squashfs.trx` (https://downloads.openwrt.org/). Tests: `TrxTests`.
