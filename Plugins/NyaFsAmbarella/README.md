# NyaFsAmbarella

Ambarella FwMod / AmbaSysFW firmware reader (`image.ambarella-fw`) for
Ambarella H22 action cameras and dashcams (AKASO Brave 8, SJCAM SJ8 Pro,
Hawkeye Firefly X, ...).

The image has an outer header with magic `0x8732DFE6` at `0x20`, a CRC32 of
the body at `0x24`, and a chain of 256-byte `FwModPartHeader` sections
(`CRC32`, version, stamp, length, load address, flags, magic `0xA324EB90`).
Sections are exposed lazily as `sectionN.bin`; nested Ambarella ROMFS
(`layout=h22`), SquashFS, DTB, uImage/ELF payloads are detected normally.

See `docs/dashcams.md` (Ambarella section).
