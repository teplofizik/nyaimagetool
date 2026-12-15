# NyaFsFlashLayout

Raw SPI-NOR flash dump reader/writer for IP cameras (Ingenic T20/T23/T31/T32/T41,
Anyka AK3918, Goke GK7201, Rockchip RV1103, Allwinner V837S, ...).

Unlike vendor update packages, these dumps have no container header: the bootloader,
kernel and root filesystem are simply concatenated at fixed offsets. The plugin
reconstructs the partition map from an `mtdparts=` string found in the U-Boot
environment / kernel command line (`jz_sfc`, `sfc0_nor`, `sfc`, `sfc_nor`,
`spi0.0`, ...). When no such string is present it falls back to a heuristic scan
for an Ingenic / Allwinner eGON / Rockchip `RKNS` / Fullhan `2BL*` / Goke `17KG` /
Realtek GPON / Broadcom (`BRCM` tag) boot signature and uImage, FIT FDT, Android
boot, SquashFS, ROMFS and JFFS2 anchors.

Router dumps validated with the heuristic: TP-Link XZ000-G3 (Realtek GPON, dual
SquashFS banks) and TP-Link AX10 (Broadcom BCM675x, squashfs at `0x40100`).

Partitions are exposed as `Unknown` elements, so the regular pipeline detects the
uImage/zImage, DTB, SquashFS, JFFS/JFFS2, ROMFS and LittleFS inside each of them.

Writing preserves the original layout: only dirty partitions are rebuilt, and the
result is returned byte-for-byte when nothing changed. A rebuilt partition must
fit its declared slot.

Reference dumps: https://github.com/themactep/ipc-firmware

## Limitations

- Only raw **SPI-NOR** dumps of at least 1 MiB are detected. Raw NAND with OOB/interleaved pages is left to the NyaFsNand plugin; UBI/UBIFS dump entry points are not reimplemented here.
- Encrypted/opaque partitions (for example some T32/T41 roots) are exposed as Unknown but cannot be decoded.
- Without mtdparts= the heuristic layout is best-effort: the last region may absorb trailing data (fonts, configs), and a custom vendor boot signature may not be recognized.
- Old SquashFS variants (1.x/2.x/3.x, the LZMA `qshs` magic used by DD-WRT/BCM47xx, and big-endian `sqsh`) are exposed as Unknown partitions; only SquashFS 4.0 little-endian is read.
- The writer keeps the declared slots: a rebuilt partition must fit; no layout resizing.
- NAND/UBI variants of the same cameras are not covered by this plugin.

## Samples

- IPC SPI-NOR dumps: https://github.com/themactep/ipc-firmware, Thingino releases, `5SeanSean/team-Sean-fw` (DCS-8000LH). Tests: `FlashLayoutTests`, `TpLinkDumpTests`.
