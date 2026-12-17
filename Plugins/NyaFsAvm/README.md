# NyaFsAvm

AVM `uimg` firmware container reader (`image.avm-uimg`, aliases `avm-uimg`,
`avm`, `uimg`, `fritz-uimg`, `fritzbox-uimg`, Priority 110). Read-only.

Used inside AVM FRITZ!Box firmware update images (for example FRITZ!Box
6591/6660 Cable). The official `.image` file is a TAR archive containing
`./var/firmware-update.uimg`; extract it and inspect the `.uimg`.

## uimg layout (big-endian)

```
0x00  u32 magic "VER3" (0x56455233)
0x04  char name[20] ("Intel_Unified_Image")
0x18  u8 year-1900, month, day
0x1C  u8 hour, minute, second (UTC)
0x20  u32 version (3)
0x24  u32 total file size
0x28  u32 partition count (1..20)
0x2C  u32 header CRC32 (field zeroed while calculating)
0x30  u32 data CRC32 (all partition payloads)
0x34  u32 part_crc[20]
0x84  u32 part_size[20]
0xD4  u8 part_device[20]
0xE8  u8 part_data[20]
0xFC  partition payloads in order
```

Header CRC, total size, partition table bounds and data CRC32 are verified.
Known device ids: `2` ATOM_KERNEL, `3` ATOM_ROOTFS, `8` ARM_KERNEL,
`9` ARM_ROOTFS, `10` GWFS. Partitions are exposed as lazy children
(`atom-kernel`, `atom-rootfs`, `arm-kernel`, `arm-rootfs`, `gwfs`, or
`part_<id>`); the normal pipeline detects FAT, SquashFS, TAR, etc. inside.

## Sources / samples

- `uimg` format tool/description: https://github.com/kingfisher63/avm_uimg
  (original: https://bitbucket.org/fesc2000/uimg-tool,
  `https://bitbucket.org/fesc2000/ffritz`)
- Official firmware example:
  `https://download.avm.de/fritzbox/fritzbox-6591-cable/deutschland/fritz.os/FRITZ.Box_6591_Cable-08.26.image`
  — TAR with `./var/firmware-update.uimg` (name `Intel_Unified_Image`,
  version 3, size `0x3aa2bfc`, 5 partitions: ATOM_KERNEL/FAT16,
  ATOM_ROOTFS/SquashFS, ARM_KERNEL, ARM_ROOTFS/SquashFS, GWFS/TAR).

## Validation

- `NyaFsTests/AvmTests.cs`: synthetic `VER3` containers with header/data
  CRC checks, partition names/lazy children, corrupt CRC rejection; plus
  header validation against the official FRITZ!Box 6591 Cable image described
  above (the full vendor image is not kept in the repository).

## Limitations

- Only the `VER3` uimg container is implemented; other AVM containers (EVA
  images, full flash backups) and AVM signing/encryption are not handled.
- Read-only; partitions are exposed as views/windows and extracted by the
  existing filesystem readers.
