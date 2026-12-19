# NyaFsAmbaRomfs

Ambarella ROMFS reader (AmbaRTOS / Ambarella SDK).

This is **not** the Linux `-rom1fs-` filesystem. It is a flat vendor blob table
used by Ambarella A7/A9/A12 (and related) firmware for DSP uCode and tuning data:
`rom_fw` partitions, `dsp.bin` / `rom.bin` in FiMi A3 camera firmware, etc.

## Plugin

`fs.ambarella-romfs` (aliases `amba-romfs`, `ambaroms`), read-only.

- Flat namespace: no directories, symlinks, devices, permissions or timestamps.

Two/three on-disk layouts are supported:

- `layout=legacy` (A7/A9/A12): 2048-byte header with `file_count` at +0, magic
  `0x66FC328A` at +4, 128-byte entries (`name[116]`, offset, length, magic
  `0x2387AB76`).
- `layout=h22` (H22 / SJ8 Pro / Brave8): magic `0x66FC328A` at +0, `file_count`
  at +4, 76-byte entries (`name[64]`, length, offset, crc32), header padded to
  6144 bytes, files padded to 2048 bytes. Per-file CRC32 is checked and exposed
  as `AmbaRomfsFile.CrcValid`.
- `layout=sj10` (SJ10 Pro): magic/count same as H22, 268-byte entries
  (`name[256]`, length, offset, crc32), header padded to `0x22000` (2048×68).

The reader exposes all files under `/` with mode `0644` and reports them as a flat
filesystem (`FsType.Unknown`).

## Usage

```
load  F:\TEMP\E1Fw.bin
ls /part2.romfs
cat /part2.romfs/orccode.bin
```

```
load.sub F:\TEMP\fimi_a3\cam_fw\fw_v1015a\A3-camera-1015-firmware\firmware.bin rom.bin
ls /
```

## Reference

- https://github.com/o-gs/dji-firmware-tools (`amba_romfs.py`)
- Ambarella A7/A9 firmware `rom_fw` / DSP uCode partitions

See `FORMAT.md`.

## Samples

- Comes inside vendor firmware: Z-CAM E1 (`F:\TEMP\E1Fw.bin`) and FiMi A3/X8 (`firmware.bin`); standalone fixture in `NyaFsTests/AmbaRomfsTests.cs`.
