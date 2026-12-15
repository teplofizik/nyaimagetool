# NyaFsAmbaRomfs

Ambarella ROMFS reader (AmbaRTOS / Ambarella SDK).

This is **not** the Linux `-rom1fs-` filesystem. It is a flat vendor blob table
used by Ambarella A7/A9/A12 (and related) firmware for DSP uCode and tuning data:
`rom_fw` partitions, `dsp.bin` / `rom.bin` in FiMi A3 camera firmware, etc.

## Plugin

`fs.ambarella-romfs` (aliases `amba-romfs`, `ambaroms`), read-only.

- 2048-byte header: `uint32 file_count`, `uint32 magic = 0x66FC328A`, `0xFF` padding.
- 128-byte file entries: `char name[116]`, `uint32 offset`, `uint32 length`,
  `uint32 magic = 0x2387AB76`.
- Entry area and every file are padded to 2048 bytes (even exact multiples).
- Flat namespace: no directories, symlinks, devices, permissions or timestamps.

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
