# NyaFsActions

Readers for Actions Semiconductor firmware containers found on Micca digital
photo frames:

- `image.actions-firmware` (aliases `actions-firmware`, `actions-eztool`,
  `eztool`) — ActionsFirmware / EZTool package (`AMAMUPUP.bin`).
- `image.actions-lfi` (aliases `lfi`, `actions-lfi`, `atj-lfi`) — Actions LFI
  firmware filesystem (`55 AA F0/F2 0F`), also detected as the `FIRM` section
  of an EZTool package.
- `image.actions-fwu` (aliases `actions-fwu`, `actions-upg`, `fwu`, `upg`) —
  Actions FWU encrypted firmware update (`fwimage.upg`).

See `docs/actions-firmware.md` for layout, real samples (Micca M1503ZM,
M1003Z, N7) and tests.
