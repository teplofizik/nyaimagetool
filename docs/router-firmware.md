# Router firmware containers (2026-12 batch)

Additional router firmware readers added in the plugin assemblies. All are
read-only; vendor signatures/checksums are preserved or reported, not
regenerated unless noted.

## TP-Link safeloader (`image.tplink-safeloader`)

`NyaFsTpLinkFw` now handles the text-table factory format produced by OpenWrt
`firmware-utils/tplink-safeloader.c` (Archer C6/C7, CPE, ...).

```
0x0000  u32 BE image size (including preamble)
0x0004  MD5(salt + image[0x14..size])     salt = 7a2b15ed...
0x0014  0x1000 vendor block (0xFF padded)
0x1014  0x800 partition table:
        fwup-ptn <name> base 0xNNNNN size 0xNNNNN\t\r\n
0x1814  partition data; base offsets are relative to 0x1014
```

- Detection requires the MD5 match and a valid `fwup-ptn` table.
- Partitions are bounds-checked; `os-image` becomes `kernel`, `file-system`
  becomes `rootfs`; `partition-table`, `soft-version`, `support-list` and
  `extra-para` metadata are decoded into options and not exposed as children.
- `soft-version` decodes text (`soft_ver:1.9.1`) and the binary struct;
  `support-list` collects distinct `product_name:` values.
- Real validation: OpenWrt 23.05.5 `tplink_archer-c6-v2-squashfs-factory.bin`
  (MD5 ok, `soft_ver 1.9.1`, `os-image` @`0x2144` size `0x23aca5`,
  `file-system` @`0x23cde9` size `0x410004`, SquashFS `hsqs`).
- Aliases: `image.tplink-safeloader`, `tp-link-safeloader`, `safeloader`,
  `tplink-sfw` (Priority 108).

Custom/non-standard safeloader salts or the reversed `QNEW` preamble layout
are not implemented; the classic binary `image.tplink-fw` v1/v2/v3 reader is
unchanged.

## Buffalo (`image.buffalo`)

`NyaFsBuffalo` decodes the public OpenWrt `firmware-utils` `buffalo-tag` /
`buffalo-enc` containers:

```
tagged:    0xA0-byte tag (product, brand, versions, region, platform, len,
           data_len) + encrypted blob at 0xA0
encrypted: "start\0" / "asar1\0" blob at offset 0
blob:      magic(6) seed(1) product_len BE32 enc_product
           version_len BE32 enc_version data_len BE32 enc_data csum BE32
```

- The `"Buffalo"` key and 256-byte bcrypt-like stream are ported from
  `buffalo-lib.c`; all three layers (product, version, data) decrypt and the
  data checksum (`buffalo_csum`, initial value = data length) is verified.
- Decrypted payloads starting with a uImage and containing a later SquashFS
  are split into `kernel`/`rootfs`; otherwise `firmware` is exposed.
- Real validation: OpenWrt 23.05.5 Buffalo WZR factory image, tag
  `WZR-HP-AG300H` v1.99, checksum ok, uImage @0, SquashFS @`0x240000`.
- Aliases: `image.buffalo`, `buffalo`, `buffalo-tag`, `buffalo-enc`
  (Priority 108).

## DrayTek DrayBoot (`image.draytek-drayboot`)

`NyaFsDraytek` reads the OpenWrt `draytek-drayboot.c` format:

```
0x000  u32 BE total length
0x008  "rDkmfaaryTedecz"
0x100  payload
end-4  u32 BE ~sum(BE32 words before it)
```

- Validates total length, signature, 4-byte payload alignment and checksum.
- Exposes `payload`; if the payload contains a uImage and SquashFS, splits
  them into `kernel`/`rootfs`.
- Only synthetic validation is available (`DraytekTests`); no vendor sample in
  the corpus yet.
- Aliases: `image.draytek-drayboot`, `draytek`, `drayboot`,
  `draytek-fw`, `vigor` (Priority 108).

## Netgear/Sercomm ZIP (`image.sercomm-netgear`)

Some Netgear/Sercomm models (e.g. WNDR3700 v5) use `mksercommfw`:

```
0x000  "sErCoMm" (7), version [0,1,0,0]
0x00B  hwID ASCII[34]
0x02D  hwVer ASCII[10]
0x037  swVer BE32
0x03F  "sErCoMm" (7)
0x1FF  checksum byte (whole image sums to 0 mod 256)
0x200  ZIP archive
```

- The ZIP entry is usually a raw flash image ending in a 71-byte Sercomm
  footer. The plugin unzips it, locates the uImage (4-byte aligned) and
  SquashFS, and exposes `kernel`/`rootfs` (or `firmware`).
- Real validation: OpenWrt 23.05.5 WNDR3700 v5 factory image (`AYB`/`A001`,
  sw `0x1054`, ZIP `WNDR3700v5.bin`, uImage @`0x50000`, SquashFS @`0x300000`,
  footer 71 bytes).
- Aliases: `image.sercomm-netgear`, `sercomm-netgear`, `netgear-sercomm`,
  `netgear-zip` (Priority 112).
- The original Speedport/Sercomm AES stage-2 format (`image.sercomm`,
  type 1/type 2) is unchanged.

## D-Link HONEYBEE (`image.dlink`, variant `HONEYBEE`)

Newer D-Link factory images (OpenWrt DAP-1330 A1) use:

```
0x00  u32 LE header size (0x48)
0x10  "HONEYBEE-FIRMWARE-<model>"
0x30  variant/version string (e.g. OpenWrt-r24106)
0x40  "Default"
0x48  uImage kernel
...   SquashFS rootfs at the board-specific offset
end-4 de ad c0 de
```

`DLinkFirmware` detects the HONEYBEE header (magic, uImage after header,
`de ad c0 de` trailer) and exposes `kernel` and `rootfs`. Real validation:
OpenWrt 23.05.5 `dlink_dap-1330-a1-squashfs-factory.bin` (product
`HONEYBEE-FIRMWARE-DAP-1330`, SquashFS @`0x240048`).

## D-Link SEAMA kernel+rootfs split (`image.seama`)

Real OpenWrt D-Link SEAMA images (DIR-600 revB, DIR-629 A1) carry a LZMA kernel
blob followed by a raw SquashFS rootfs inside the record image. The SEAMA
plugin now scans for a validated SquashFS superblock and exposes `kernel` and
`rootfs` instead of one opaque `image`; signature-only records and single
images without a SquashFS remain unchanged.

## Generic uImage + trailing rootfs (`image.uimage-rootfs`)

`NyaFsUboot` gains a low-priority (10) generic composite plugin for raw legacy
uImage files with a trailing SquashFS rootfs (e.g. OpenWrt D-Link DIR-825 C1
factory image, custom uImage+SquashFS images without vendor trailer):

- Requires uImage magic/type, valid `ih_size`, and a later SquashFS superblock
  with a power-of-two block size.
- Exposes `kernel` (`[0, rootfs)`) and `rootfs`; vendor plugins at priority
  >=100 still win when they match.
- Real validation: OpenWrt 23.05.5 `dlink_dir-825-c1-squashfs-factory.bin`
  (rootfs @`0x240000`), synthetic uImage + built SquashFS in `UImageRootfsTests`.

## Netgear (`image.netgear`)

Public formats: CHK (`*#$^` header with board id, kernel/rootfs lengths and
CRC32 fields) and text IMG (`device:`/`version:`/`region:` header + optional
uImage + SquashFS). Read-only; checksums/signatures are not verified or
regenerated. See `Plugins/NyaFsNetgear/README.md` and references:
OpenWrt `firmware-utils/src/mkchkimg.c`; OpenWrt 23.05.5 WNDR3700/WNDR4700
factory IMG downloads; Netgear WNDR3700 V1.0.16.98 NA vendor IMG.
