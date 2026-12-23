# NyaFsMcuFs

Small filesystems for MCU internal/external flash. Most are read/write; STfs is
read-only.

| Format | Plugin | Direction | Reference |
| --- | --- | --- | --- |
| littlefs v2 | `fs.littlefs` | read/write | <https://github.com/littlefs-project/littlefs> |
| SPIFFS | `fs.spiffs` | read/write | <https://github.com/pellepl/spiffs> |
| JEEFS (JetHome EEPROM) | `fs.jeefs` | read/write | <https://github.com/jethome-iot/jeefs> |
| NASA EEFS (EEPROM) | `fs.eefs` | read/write | <https://github.com/nasa/EEFS>, <https://github.com/feilipu/avr_eefs> |
| EepromFS (slot EEPROM) | `fs.eepromfs` | read/write | <https://github.com/slviajero/EepromFS> |
| MjolnFS (AT24C EEPROM) | `fs.mjolnfs` | read/write | <https://github.com/styropyr0/MjolnFS> |
| OSFS (Arduino EEPROM) | `fs.osfs` | read/write | <https://github.com/charlesbaynham/OSFS> |
| STfs (BACKPMAN v2.0) | `fs.stfs` | read-only | <https://github.com/Indemsys/Backup-controller_BACKPMAN-v2.0> (`Software/Azure_RTOS_Example2/App/STfs`) |
| NyaMcuFs (ROM blobs) | `fs.nyamcufs` | read/write | <https://github.com/teplofizik/nyamcufs> |
| Microchip MPFS2 | `fs.mpfs2` | read/write | <https://github.com/rene-d/mpfs2>, <https://github.com/Microchip-MPLAB-Harmony/net> |
| NuttX SMARTFS | `fs.smartfs` | read/write | <https://github.com/apache/nuttx/tree/master/fs/smartfs>, <https://github.com/shizacat/smartfs-tools> |
| Apache Mynewt NFFS v1 | `fs.nffs` | read/write | <https://github.com/apache/mynewt-core/tree/master/fs/nffs> |
| Contiki / Contiki-NG Coffee | `fs.coffee` | read/write | <https://github.com/contiki-ng/contiki-ng/tree/master/os/storage/cfs> |
| NuttX NXFFS | `fs.nxffs` | read/write | <https://github.com/apache/nuttx/tree/master/fs/nxffs> |
| Tuxera Reliance Edge | `fs.redfs` | read/write | <https://github.com/tuxera/reliance-edge> |
| Microchip MPFS Classic (v1) | `fs.mpfs-classic` | read/write | <https://github.com/Microchip-MPLAB-Harmony/net> (`utilities/mpfs_generator/src_mpfs2`) |
| NuttX CROMFS | `fs.cromfs` | read/write | <https://github.com/apache/nuttx/tree/master/fs/cromfs>, <https://github.com/apache/nuttx/blob/master/tools/gencromfs.c> |
| NuttX XIPFS | `fs.xipfs` | read/write | <https://github.com/apache/nuttx/tree/master/fs/xipfs> |
| NuttX MNEMOFS | `fs.mnemofs` | read/write | <https://github.com/apache/nuttx/tree/master/fs/mnemofs> |
| RT-Thread CROMFS (`CROMFSMG`) | `fs.rt-cromfs` | read/write | <https://github.com/RT-Thread/rt-thread/tree/master/components/dfs/dfs_v1/filesystems/cromfs> |
| RT-Thread UFFS (NAND) | `fs.uffs` | read/write | <https://github.com/RT-Thread-packages/uffs> |

Format documentation:

- [JEEFS](../../docs/jeefs.md), [EEFS](../../docs/eefs.md), [EepromFS](../../docs/eepromfs.md), [MjolnFS](../../docs/mjolnfs.md), [OSFS](../../docs/osfs.md), [STfs](../../docs/stfs.md), [NyaMcuFs](../../docs/nyamcufs.md)
- [MPFS2](../../docs/mpfs2.md), [MPFS Classic](../../docs/mpfs-classic.md), [SMARTFS](../../docs/smartfs.md), [NFFS](../../docs/nffs.md), [Coffee](../../docs/coffee.md), [NXFFS](../../docs/nxffs.md), [Reliance Edge](../../docs/redfs.md), [NuttX CROMFS](../../docs/cromfs.md), [RT-Thread CROMFS](../../docs/rtcromfs.md), [XIPFS](../../docs/xipfs.md), [MNEMOFS](../../docs/mnemofs.md), [UFFS](../../docs/uffs.md)
- [littlefs/SPIFFS examples](../../docs/loading_examples.md) (section “MCU filesystems”)

## Writing

Format an image from a filesystem tree:

```text
load backup.bin
set ramfs size 1M                 # optional for SMARTFS/littlefs
file /hello.txt ./hello.txt rw-r--r-- 0 0
store out.bin ramfs smartfs       # or littlefs, spiffs, jeefs, mpfs2, mjolnfs
```

STfs is read-only. MPFS2 writes an uncompressed 2.1 image (no index/gzip);
SMARTFS options are `set ramfs smartfs.sector|erase|maxname`.
NFFS writes a fresh clean version-1 image (`set ramfs nffs.areas 2..64`,
default 4; `FsSize` split equally or auto-sized), with `lost+found` included.
Coffee writes a fresh flat Coffee image (`set ramfs coffee.physical true|false`
for physical erased-0xFF vs logical erased-0x00 bits; fixed 256-byte pages /
16-byte names).
NXFFS writes a fresh flat image (`set ramfs nxffs.blocksize <64..65536 pow2>`,
default 512; `set ramfs nxffs.erased 255|0`); reader auto-detects block size
and erase state from the `Blck` headers.
Reliance Edge writes a fresh layout-v5 image with 4096-byte blocks
(`set ramfs redfs.inodes 0|<count>`, `set ramfs redfs.sector-size 128..4096`,
default 512); reader supports inline and external imap, dynamic block/sector
sizes from the master block, symlinks, hardlinks, uid/gid/perms and mtime.
MPFS Classic writes a flat 17-byte-entry FAT + DLE-escaped file data image
(`set ramfs mpfs-classic.reserve 0|<offset>`, default 0; uppercase 12-char
names; option preserves reserved flash offset and FsSize).
CROMFS writes a fresh flat compressed image (packed 20-byte nodes, directory
peer chains with `.`/`..` links, 512-byte ZV LZF/uncompressed blocks,
read-only 0444/0555 modes, no options; sizes derive from content).
XIPFS writes a fresh version-2 volume with dual superblocks and a metadata
generation ring (`set ramfs xipfs.block-size 512`, `xipfs.erase-size 4096`,
`xipfs.blocks 0` to derive from FsSize or default 64; loaded geometry and
FsSize are preserved; files are contiguous erase-block extents).
MNEMOFS writes a fresh version-1 volume (`set ramfs mnemofs.page-size 512`,
`mnemofs.pages-per-block 16`, `mnemofs.blocks 0` to derive from FsSize or
default 32; loaded geometry/FsSize preserved; erase-block directories with
packed history-head dirents and CTZ page chains for files).
RT-Thread CROMFS writes a fresh `CROMFSMG` compressed image (256-byte header,
16-byte-aligned directory streams, zlib-compressed files; sizes derive from
content, no options). It is distinct from NuttX CROMFS (`fs.cromfs`).
UFFS writes a fresh raw NAND UFFS image (`set ramfs uffs.page-size 512`,
`uffs.spare-size 0` auto, `uffs.pages-per-block 32`, `uffs.blocks 0`,
`uffs.status-offset 5` in 0..127, `uffs.ecc soft|none` (default soft, none =
UFFS_ECC_NONE with no ECC bytes and tag_ecc=FFF); loaded geometry/FsSize/ECC
preserved; 8-byte spare tags with optional split around the status byte,
CRC16 mini-header, soft ECC, DIR/FILE/DATA blocks, implicit root; page sizes
256..4096, spare up to 128; empty all-FF volumes are not auto-detectable
because UFFS has no superblock).

NyaMcuFs writes a fresh deterministic format-v1 image
(header | directory blocks | names | file data); the format has no
free-space/allocation tables, so editing rebuilds the whole blob. Optional
`set ramfs nyamcufs.align <power-of-two>` (1..65536, default 1) pads file data
offsets like upstream `nmfs_gen.py --data-align`.

`tohex <in> <out> [base]` (from `NyaFsMcuImage`) converts any raw `.bin` to
Intel HEX for flashing.

## Samples

- littlefs: `public/mcu/littlefs.bin` (corpus); tests `NyaFsTests/LittleFsTests.cs`.
- SPIFFS: `public/mcu/test.spiffs` (corpus); tests `NyaFsTests/SpiffsTests.cs`.
- JEEFS: `NyaFsTests/Fixtures/jeefs/eeprom-8k.bin` (real JXD-CPU-E1ETH dump),
  tests `NyaFsTests/JeefsTests.cs`.
- EEFS: `NyaFsTests/Fixtures/eefs/eefs-8k.bin` (generated by NASA
  `geneepromfs`), corpus `public/mcu/eefs-8k.bin`, tests `NyaFsTests/EefsTests.cs`.
- EepromFS: `NyaFsTests/Fixtures/eepromfs/eepromfs-4k.bin` (original library +
  fake Wire), corpus `public/mcu/eepromfs.bin`, tests `NyaFsTests/EepromFsTests.cs`.
- MjolnFS: `NyaFsTests/Fixtures/mjolnfs/mjolnfs-4k.bin` (original library +
  fake Wire), corpus `public/mcu/mjolnfs.bin`, tests `NyaFsTests/MjolnFsTests.cs`.
- OSFS: `NyaFsTests/Fixtures/osfs/osfs-1k.bin` (original library, packed AVR
  layout), corpus `public/mcu/osfs.bin`, tests `NyaFsTests/OsfsTests.cs`.
- STfs: `NyaFsTests/Fixtures/stfs/stfs-sample.bin` (generated by the original
  STfs sources), corpus `public/mcu/stfs.bin`, tests `NyaFsTests/StfsTests.cs`.
- NyaMcuFs: `NyaFsTests/Fixtures/nyamcufs/{romfs,tree}.bin` (official short
  files example and a generated aligned/Unicode tree), tests
  `NyaFsTests/NyamcuFsTests.cs`.
- MPFS2: `NyaFsTests/Fixtures/mpfs2/test.bin` (official `MPFS2.jar` output),
  corpus `public/mcu/mpfs2.bin`, tests `NyaFsTests/Mpfs2Tests.cs`.
- SMARTFS: `NyaFsTests/Fixtures/smartfs/smartfs.bin` (generated by
  `smartfs-tools`), corpus `public/mcu/smartfs.bin`, tests
  `NyaFsTests/SmartFsTests.cs`.
- NFFS: `NyaFsTests/Fixtures/nffs/nffs-sample.bin.gz` (1 MiB, 4 x 256 KiB
  areas, generated by the original Apache Mynewt `fs/nffs` C sources) and
  `nffs-empty.bin.gz` (official `nffs_format`), tests `NyaFsTests/NffsTests.cs`.
- Coffee: `NyaFsTests/Fixtures/coffee/coffee-sample.bin.gz` (512 KiB physical
  image generated by the original Contiki `cfs-coffee.c`, with obsolete page
  and micro-log records) and `coffee-empty.bin.gz` (official format), tests
  `NyaFsTests/CoffeeTests.cs`.
- NXFFS: `NyaFsTests/Fixtures/nxffs/nxffs-sample.bin.gz` (512 KiB image
  generated by the original NuttX `fs/nxffs` C sources with a fake 512-byte
  block NOR MTD, 8 active files/2 deleted inodes, multi-block file, false
  magic in payload) and `nxffs-empty.bin.gz` (official format), tests
  `NyaFsTests/NxffsTests.cs`.
- Reliance Edge: `NyaFsTests/Fixtures/redfs/redfs-sample.bin.gz` (16 MiB
  original Reliance Edge 3.x host-tool image: block 4096/sector 1024/300
  inodes, 274 entries, 260-file directory, 300000-byte file, symlinks,
  hardlink, deleted file), `redfs-external-512.bin.gz` (2 MiB, block 512,
  external imap), `redfs-mutated.bin.gz` (C# writer output modified by
  original library: COW metaroot toggled, rename/mkdir) and
  `redfs-empty.bin.gz` (official `redfmt`), tests `NyaFsTests/RedfsTests.cs`.
- MPFS Classic: `NyaFsTests/Fixtures/mpfs-classic/mpfs-classic-sample.bin`
  (5854-byte official Microchip `MPFSClassicBuilder` output, 21 files with
  DLE-escaped bytes and trailing zeros) and `mpfs-classic-reserved.bin`
  (65536-byte raw flash image with the same data at reserved offset 32768);
  C# writer output is byte-identical to both, tests
  `NyaFsTests/MpfsClassicTests.cs`.
- CROMFS: `NyaFsTests/Fixtures/cromfs/cromfs-sample.bin` (37196-byte raw
  image from the original NuttX `tools/gencromfs.c`: 156 nodes, 257 ZV
  blocks, 143 files/4 directories, nested tree, UTF-8 and 100-char names,
  50000-byte file, LZF and uncompressed blocks); C# writer output is
  byte-identical to the official fixture, tests `NyaFsTests/CromfsTests.cs`.
- XIPFS: `NyaFsTests/Fixtures/xipfs/xipfs-sample.bin.gz` (262144-byte raw
  image generated by the original NuttX `xipfs_flash.c`/`xipfs_meta.c` with a
  RAM MTD: 512/4096 geometry, 64 erase blocks, 44 final entries, generation
  49 in a wrapped 4-slot ring, deleted `gone.txt`, empty file, 5000/9000-byte
  files spanning erase blocks, UTF-8 and 31-byte names); original
  `xipfs_meta_mount` mounts fixture and C# writer outputs, tests
  `NyaFsTests/XipfsTests.cs`.
- MNEMOFS: `NyaFsTests/Fixtures/mnemofs/mnemofs-sample.bin.gz` (262144-byte
  raw image generated by the original NuttX `fs/mnemofs` VFS with a RAM NAND
  MTD: 512-byte pages, 16 pages/block, 32 blocks, relocated root in block 28,
  29 entries / 25 files / 4 dirs, history chains, tombstones, directory
  relocation, 5000/9000-byte files, 30-byte and UTF-8 names); original NuttX
  VFS mounts fixture and C# writer outputs, tests
  `NyaFsTests/MnemoFsTests.cs`.
- RT-Thread CROMFS: `NyaFsTests/Fixtures/rtcromfs/rtcromfs-sample.bin.gz`
  (9217-byte raw image generated by independent Python builder: 48 entries /
  44 files / 4 dirs, 50000-byte and incompressible 4096-byte files, 255-byte
  and UTF-8 names); original RT-Thread `dfs_cromfs.c` mounts fixture and C#
  writer outputs, tests `NyaFsTests/RtCromfsTests.cs`.
- RT-Thread UFFS: `NyaFsTests/Fixtures/uffs/uffs-sample.bin.gz` (811008-byte
  raw NAND image generated by original UFFS C library/file emulator:
  512+16 pages, 32 pages/block, 48 blocks, bad block 5, 24 entries / 20
  files / 4 dirs, rewritten/deleted/renamed history, 50000-byte file via
  DATA blocks, long/UTF-8 names, empty file/dir); original UFFS oracle reads
  fixture and C# writer outputs for 512/2048/4096, ECC_NONE, status offset
  0 and split status 9; duplicate block/page and layout tests in
  `NyaFsTests/UffsTests.cs` (6 tests).
