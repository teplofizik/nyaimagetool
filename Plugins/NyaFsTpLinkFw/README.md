# NyaFsTpLinkFw

TP-Link router firmware with the classic binary `v1`/`v2`/`v3` header — the
format used by stock Archer/TL-WR images and by OpenWrt `factory.bin` images.

## Plugin

- `image.tplink-fw` (aliases `tp-link-fw`, `tplink-stock`, `tplink-firmware`,
  Priority 108)

Parsed partitions:

- `bootloader` — v2/v3 (immediately after the 0x200 header) and v1 when the
  bootloader length is declared;
- `kernel` — v1/v2 from the header offsets, v3 from the second header at
  `0x20200` (payload at `0x20400`);
- `rootfs` — SquashFS/CramFS/... payload, detected by the pipeline.

Header fields (version, firmware version, vendor, hw-id/hw-rev, stored MD5,
partitions) are shown by `inspect`. Read-only: vendor MD5/signature is not
regenerated, and v3 RSA signatures are not checked.

Robustness: v3 images without a valid second header (Padavan) are parsed with
the v2 layout, and a stale `rootfs_ofs` (TL-WR740N) falls back to scanning for
a SquashFS 4 superblock after the kernel.

DD-WRT full-flash images can wrap the firmware part in a second TP-Link v1
header after a bootloader area (for example WR1043ND v1: header at `0x0`,
bootloader at `0x200` length `0x1c310`, inner header at `0x20200`, kernel
gzip at `0x20400`, SquashFS 3.1 big-endian LZMA `qshs` rootfs at `0x120200`).
The v1 parser detects that inner header (its offsets are relative to the inner
header and `inner.fw_length + inner_offset == file size`), exposes the
`bootloader`, `kernel` and `rootfs` partitions, and the legacy `qshs`/`shsq`
SquashFS magic is recognized so `fs.squashfs` attaches to the rootfs.

This is a different format from the newer signed TP-Link images (Tapo / Omada
`fw-type:`), which are handled by the private `NyaFsTpLink` plugin.

## Safeloader images

Newer factory images (Archer C6/C7, CPE and other safeloader devices) use the
text-table format from OpenWrt `firmware-utils/tplink-safeloader.c`:

```
0x0000  u32 BE image size (including preamble)
0x0004  MD5(salt + image[0x14..size])
0x0014  0x1000 vendor/header block (0xFF padded)
0x1014  0x800 image partition table ("fwup-ptn <name> base 0x... size 0x...")
0x1814  partition data; base offsets are relative to 0x1014
```

Handled by `image.tplink-safeloader` (aliases `tp-link-safeloader`,
`safeloader`, `tplink-sfw`, Priority 108) in this assembly. The MD5 is
verified, `soft-version` / `support-list` metadata is decoded, and
`os-image` / `file-system` are exposed as `kernel` / `rootfs` children
(metadata partitions are skipped). Image partition offsets and sizes are shown
in `inspect`; the image is read-only.

Validated on the real OpenWrt 23.05.5 Archer C6 v2 factory image
(`sof_ver 1.9.1`, kernel @`0x2144`, SquashFS @`0x23cde9`).

## Usage

```
inspect Archer_C7_v2_factory.bin
load.sub Archer_C7_v2_factory.bin rootfs
```

Reference: OpenWrt `firmware-utils` (`mktplinkfw.c`, `mktplinkfw2.c`) and
https://github.com/xdarklight/mktplinkfw3 (header layout description).

See `FORMAT.md`.

## Samples

- Header spec/tool: https://github.com/xdarklight/mktplinkfw3 (OpenWrt firmware-utils). Real sample: Archer C7 v2 OpenWrt factory image (LZMA kernel + SquashFS). Tests: `TpLinkFwTests`.
