# Anjvision / Anjoy `ANJOY888` firmware

Vendor update file for Anjoy/Anjvision cameras (Fullhan FH8852, MStar
SigmaStar boards). Little-endian.

## Outer header (16 bytes)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x00 | char[8] | magic `ANJOY888` |
| 0x08 | u32 | vendor checksum (algorithm not fully identified) |
| 0x0C | u32 | total file size |

## Info block (from 0x10)

| Offset | Type | Meaning |
|--------|------|---------|
| 0x10 | u32 | version (`3` in all known samples) |
| 0x14 | u32 | kernel offset, absolute (`0x614` in all samples) |
| 0x18 | u32 | kernel size (uImage header + data) |
| 0x1C | u32 | kernel CRC32 (standard reflected, over the kernel bytes) |
| 0x20 | char[] | board/model string, NUL padded (`FH8852V200_LINUX`, `MSTAR_I6_LINUX_3...`) |

`0x614` = 16 (outer header) + `0x604` (info block incl. model and zero padding),
so the kernel uImage starts right there.

## Payload

```
[kernel uImage]  at kernel_offset, kernel_size bytes
[rootfs SquashFS] right after it, to the end of the file (zero padded)
```

Kernel CRC32 example: FCA30 `0x0787a6a4`, MC300 `0xa4d506ba` — both match
`crc32(kernel)` (poly `0xEDB88320`, init/xor `0xFFFFFFFF`).

## Sample (`firmware_FCA30_V0_V3_0_6_5_LIGHT_202202111743.bin`, 6 353 588 B)

```
ANJOY888  checksum 0x56fa0998  total 6 353 588
version 3  kernel @0x614 size 0x16cca0 crc32 0x0787a6a4  model FH8852V200_LINUX
kernel: uImage 27 05 19 56, Linux-4.9.129, size 0x16cc60
rootfs: SquashFS hsqs @0x16d2a4, 4 857 856 B (incl. zero padding)
```

## References

- `OpenIPC/python-anjoy` `anjoy/firmware.py` — header fields (checksum
  interpretation marked TBC there).
- Vendor firmware mirror with `.bin` files:
  `https://tehno32.ru/download/anjvision_firmware`; official downloads
  `https://www2.anjvision.com/download/`.
- Verified samples: FCA30 3.0.6.5, MC300E12.5 3.0.2.3, MC500L 3.0.4.7.
