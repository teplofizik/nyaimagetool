# NyaFsGoldshell

Goldshell ASIC miner firmware containers (`.cpb` / `.ius`).

## `.cpb`

Goldshell CPB update package:

| Offset | Field |
|---|---|
| `0x000` | ASCII file name (`firmware-MCB_V5_4.tgz` etc), NUL padded to `0x80` |
| `0x080` | u32 compressed gzip size |
| `0x200` | gzip stream: tar with `firmware.ius` + `firmware.ius.sig` |
| `0x200 + gzip_size` | signature/trailer (287 bytes in MiniDOGE, 1754 in KA-Box) |

The plugin decompresses the gzip tar and exposes `firmware.ius` and
`firmware.ius.sig` as children; `firmware.ius` is then handled recursively.

## `.ius`

Goldshell IUS firmware container (`+ius` magic, version 2):

- `0x00` magic `+ius`, `0x04` version 2;
- `0x10` version string (e.g. `2.2.7`), `0x1c` section count;
- `0x20` + `i * 16`: section records:
  - u32 flags/sector offset: high byte flags (`0x82` / `0x01`), low 24 bits
    multiplied by 512 gives the absolute offset;
  - u32 id/index, u32 extra (`0x40000`), u32 size.
- Section kinds are recognised from their headers:
  - `+isi` (512-byte header, name at `+0x40`, payload at `+0x200`) — exposed as
    the payload (for example `uboot0`);
  - legacy uImage (type 2 = `kernel`, type 3 = `ramdisk`);
  - SquashFS rootfs (`hsqs` / `sqsh`) — `rootfs.squashfs`;
  - boot configuration text (`items.start...`) — `boot.script`;
  - otherwise raw section (`sectionN`).

Sections are exposed as lazy windows, so the pipeline recursively detects
uImage/kernel, cpio ramdisk, SquashFS and ext4 contents.

## Samples and tests

Real samples (corpus `private/vendor-raw/`):

- `goldshell-minidoge.cpb` — 22,893,056 bytes, `firmware-MCB_V5_4.tgz`,
  gzip 22,892,257 B, trailer 287 B; IUS `2.2.7`, 8 sections: 2× `uboot0`,
  `boot.script`, 2× uncompressed uImage ramdisk (cpio LZO), 2× uImage kernel
  `Linux-3.10.0-infotm` (zImage), 32 MiB ext4 raw section;
- `goldshell-kabox.cpb` — 15,442,432 bytes, `firmware-MCB_V6_3_5.tgz`,
  gzip 15,440,166 B, trailer 1754 B; IUS `2.2.9`, 6 sections: 2× `uboot0`,
  `boot.script`, ramdisk, kernel `Linux-3.10.0-infotm`, SquashFS rootfs
  (11,882,496 B).

Tests: `GoldshellTests` (`GoldshellTests.cs`, 3 tests). `inspect` on real
`.cpb` samples recursively shows `firmware.ius/...` sections.
