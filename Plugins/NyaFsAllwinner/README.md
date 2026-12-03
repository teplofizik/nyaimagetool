# NyaFsAllwinner

Allwinner/Sunxi containers found in cheap IP cameras and TV boxes:

- `image.egon` (aliases `sunxi-egon`, `boot0`, `egon-bt0`) — `full_img.fex`
  (SJCAM Allwinner V3): eGON.BT0 boot0 + Android boot @0x40000 + SquashFS
  rootfs + JFFS2 data + JPEG splash.
- `fs.squashfs-allwinner` — SquashFS with the Allwinner/Tina shuffled
  superblock (`inode_count` at 0x1C); the first 0x20 bytes are normalised in
  memory and the standard SquashFS reader takes over.

```text
load full_img.fex
ls /
load.sub full_img.fex rootfs
```

## Samples

- SJCAM V3 samples `allwinner.img`, `full_img.fex`, `SJCAM001.bin` from
  https://github.com/keowu/sjcam.
- Tests: `NyaFsTests/SjcamsTests.cs`, `AllwinnerSquashFsTests.cs`.
