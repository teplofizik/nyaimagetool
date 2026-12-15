# NyaFsAnjoy

Anjvision / Anjoy camera firmware (`ANJOY888`), used by Fullhan FH8852 and
MStar/SigmaStar boards (MC300/MC500/MC800/FCA30 series).

- `image.anjoy` (aliases `anjoy`, `anjvision`, `anjvision-firmware`) —
  read-only. Exposes `kernel` (legacy uImage) and `rootfs` (SquashFS) as lazy
  children:

```text
load firmware_FCA30_...bin
ls /                 # kernel, rootfs
load.sub <file> rootfs
ls /                 # squashfs root
```

Header internals (kernel offset/size, kernel CRC32, board model) are shown in
`inspect` options; the kernel CRC32 is verified.

See [FORMAT.md](FORMAT.md).

## Samples

- Public mirror with vendor `.bin` files: https://tehno32.ru/download/anjvision_firmware (FCA30/MC300/MC500L...), official index: https://www2.anjvision.com/download/. Corpus sample: `private/vendor-raw/anjoy-fca30-3.0.6.5.bin`. Tests: `AnjoyTests`.
