# NyaFsAncientFs

External plugin for legacy filesystems and wrappers. Supported formats:
CP/M 2.2/3, TRS-80 DMK with CP/M or TRSDOS/LDOS, Tandy CoCo Disk BASIC,
ImageDisk (`.imd`), WOZ/SCP Apple II 5.25", Commodore DOS (`.d64`), Atari DOS 2.x
(`.atr`), Apple ProDOS (`.po`), Amiga OFS/FFS (`.adf`), Amiga
PFS3/PFS2/AFS/muAF/muPF, Amiga Smart File System SFS\0/SFS\2, RedoxFS (Redox OS), NILFS2, DragonFly BSD HAMMER1 and HAMMER2, Symbian OS / EPOC ROFS, SCO UnixWare/OpenServer BFS, VMware VMFS6 (read-only), OpenVMS ODS-5/VMS EFS and RDB
partitioning (`.hdf`), SGI IRIX EFS
(raw/volume-header disks and CD images), Amstrad CPC AMSDOS/DSK, AtheOS /
Syllable AFS (B+tree directories, journal replay), Plan 9 kfs and Fossil, Macintosh
File System (MFS, 1984), UNIX V6, OS-9 RBF (6809/68k/OS-9000), RT-11 (PDP-11 / DVK / UKNC), TR-DOS (ZX Spectrum),
ANDOS, MicroDOS and NORD (Elektronika BK-0010/0011), Disk Copy 4.2 images and
StuffIt 1.x/3.x archives.

## TRS-80 DMK (CP/M)

```text
load "CPM QC.dmk"
ls /
```

Reads the standard 40-track, 18-sector, 256-byte TRS-80 Model 4 CP/M layout:
DMK track headers/IDAMs are unpacked into a CP/M sector image (2 reserved
tracks, 2 KiB blocks, 128 directory entries, skew 2).

## TRS-80 DMK (TRSDOS family / LS-DOS)

```text
load "CHURCH DATA.dmk"
ls /
export out/

store fresh.dmk ramfs trsdos
```

Reads TRSDOS 1.3, TRSDOS 2.3, TRSDOS 6, LDOS 5 and LS-DOS 6 disks. The
directory cylinder comes from the boot sector (normally 17 or 20), sector 0
holds the granule allocation table, sector 1 the hash index table and the rest
of the cylinder the directory. TRSDOS 1.3 uses 48-byte entries with 13
extents, 3-sector granules and 1-based sector numbers; the 2.3 family uses
32-byte entries with four extents plus FXDE continuation entries and 5-sector
(SD) or 6-sector (DD) granules. `BOOT.SYS`/`DIR.SYS` and TRSDOS 1.3's
`SYS0.SYS`..`SYS14.SYS` system files are exposed like ordinary files.

`store` rebuilds a fresh LS-DOS 6.3 data disk (128 entries) by default. Set
`layout: "1.3"` in the build options, or `set ramfs trsdos.layout 1.3` before
`store`, for a TRSDOS 1.3 data disk (80 entries, 3-sector granules);
`layout: "newdos80"` builds a 40-cylinder, single-sided, 18-sector NEWDOS/80
data disk (5-sector granules, 2 granules per lump, directory at lump 17, 144
entries, PDRIVE table in cylinder 0 sector 2); `layout: "dosplus"` builds a
40-cylinder, single-sided, 18-sector DOSPLUS 3.5 data disk (6-sector granules,
3 per cylinder, GAT version 0x35, lockout table 0xF8, 128 entries); `layout:
"multidos"` builds a 40-cylinder, single-sided, 10-sector MultiDOS 1.6 data
disk (5-sector granules, 2 per cylinder, directory cylinder 17, 64 entries,
`NoDOS/Ind` marker); `layout: "multidos210"` builds a 40-cylinder,
single-sided, 18-sector MultiDOS 2.10 data disk (6-sector granules, 3 per
cylinder, directory cylinder 17, 128 entries, GAT version 0xFF). Both MultiDOS
layouts start from the real resident templates embedded in the plugin, so the
system files (`DOS/SYS`, `Command/DOL`, `DIR/SYS`, ...) are preserved and the
result is a full system disk, not just a data disk. The `name` and `date`
options set the disk label; user files are added without touching the resident.

The reader also decodes NEWDOS/80 (single and double density, single and
double sided, via its PDRIVE lumps), TRSDOS 2.7DD/2.8, DOSPLUS 3.5/IV,
MultiDOS 1.5/2.10, double-sided LDOS/LS-DOS images and LDOS/LS-DOS/DOSPLUS
and NEWDOS/80 partitions inside HDV hard disks. TRSDOS 2.7SD and HDV writing
are not supported.

## TRS-80 HDV hard disk

```text
load "m3-ldos531.hdv"
ls /

load.sub "m4-lsdos631.hdv" "PART-1"
ls /
```

Reads the HDV container used by xtrs, FreHD and sdltrs: a 256-byte header
(`56 CB`, version `10`/`11`) followed by 256-byte sectors in cylinder order,
head by head. Partitions are not listed in a table; each one starts with a
boot sector (`00 FE`) and its GAT names the shape. The plugin finds the
partitions, exposes each as a child (its GAT name, or `partitionN`), and maps
it to the linear volume that LDOS sees: one side with `heads × 32` sectors per
logical cylinder. LDOS 5, LS-DOS 6 and DOSPLUS 3 `GAT`/`HIT`/directory layouts
are read, including head-split partitions (`heads = 1`) and partitions that
start at a nonzero cylinder or head. NEWDOS/80 partitions are one head each;
their PDRIVE slots give the cylinder count, granules per lump and sectors per
granule, and the partition's boot sector gives the directory lump. Reads past a
trimmed image return zeros. HDV images are read-only.

## Tandy CoCo Disk BASIC

```text
load "Robert Rhythm_SS.35T.18S.dsk"
ls /
```

Reads raw 35/40-track CoCo `.dsk` images: directory track 17, 32-byte entries,
granule-map chains and 9-sector granules.

## ImageDisk (`.imd`)

```text
load "DISKUTIL IMPORTANT.imd"
ls /
```

Unpacks IMD tracks into a raw `disk.dsk` child; mixed-sector tracks are
packed into the largest sector size and padded. Normal CoCo, CP/M, ProDOS and
FAT detection then runs on that child.

## WOZ Apple II 5.25"

```text
load "M&M Software - RT1225 Convert It.woz"
ls /
```

Decodes 6-and-2 GCR tracks into ProDOS logical-sector order and exposes a
`disk.po` child. Only 5.25" 16-sector ProDOS-order output is supported.

## SCP Apple II flux

```text
load clean_prodos.scp
ls /
```

Applies a 4 µs PLL to the flux timings, decodes 6-and-2 GCR and exposes the
same `disk.po` child. Standard 300 rpm single-sided 35-track images only.


## Apple ProDOS

```text
load samples.po
ls /
```

Reads ProDOS 8 `.po` images: volume directory at block 2, 39-byte directory
entries, seedling/sapling/tree file storage and subdirectories. ProDOS index
blocks use the split low/high block-pointer tables.

`store` rebuilds a fresh 140K ProDOS volume with a flat root directory.

## Atari DOS 2.x

```text
load dos25.atr
ls /
```

Reads Atari DOS 2.0/2.5 ATR images: 16-byte ATR header, sector size from the
header, flat directory at sector 360 and contiguous file sectors.

`store` rebuilds a fresh 720x128-byte ATR with files contiguous from sector 4;
only flat root files are supported.

## Amiga OFS/FFS

```text
load extras.adf
ls /
```

Reads 880K ADF images with OFS or FFS data blocks: root header/hash table,
directory data blocks, file header data-block lists, file extension blocks and
OFS `nextData` chains.

`store` rebuilds a fresh 880K FFS image with flat root files (max 72 blocks
per file).

## Commodore DOS

```text
load cool.d64
ls /
```

Reads standard 35-track 1541 `.d64` images: BAM, directory chain and file
chains. CBM DOS is flat; SEQ/PRG/USR/REL files are exposed at the root.
PETSCII names are converted to readable ASCII where possible.

## UNIX V6

```text
load ra1boot.rx50
ls /
```

Reads the V6 filesystem used on RX50/RD52 media: 512-byte blocks, superblock
at block 1, 32-byte inodes from block 2, 16-byte directory entries and `ILARG`
single-indirect block mapping. Device nodes are exposed as char/block entries.

## RT-11 (PDP-11 / DVK / UKNC)

```text
load F:\NYAFS\Images\public\ancient\rt11v53.dsk
ls /
```

Reads RT-11 volumes: 512-byte blocks, 2-block directory segments starting at
block 6, RADIX-50 6.3 names, contiguous files and protected/read-only flags.
Read-only.

## TR-DOS (ZX Spectrum)

```text
load F:\NYAFS\Images\public\ancient\trdos-size-matters.trd
ls /
```

Reads raw `.trd` images: 256-byte sectors, 16 sectors per track, a 128-entry
catalogue at 0, disk information at `0x800` and contiguous track/sector data.
Read-only.

## ANDOS (BK-0010/0011)

```text
load F:\NYAFS\Images\public\ancient\andos-multi.img
ls /
```

Reads ANDOS FAT12 volumes: 512-byte sectors, 4-sector clusters, 112-entry
root directory, BK load address and flat numbered subdirectories. Read-only.

## MicroDOS (BK-0010/0011)

```text
load F:\NYAFS\Images\public\ancient\bk-mkdos-chekit.img
ls /
ls PROG
```

Reads the MicroDOS block format: the catalog lives in the first blocks,
records are 24 bytes, files are contiguous and subdirectories are flat
numbered records. The same layout is used by NORTON and MKDOS, so those
disks are readable too; NORD and the AO-DOS extended format are left to
their own readers. Read-only.

## NORD (BK-0010/0011)

```text
load F:\NYAFS\Images\public\ancient\nord-1.bkd
ls DRIVERS
ls PASCAL
```

Reads NORD 2.x/3.5 disks: MicroDOS-style catalog, NORD end-of-catalog
markers, subdirectories and logical disks (`.F:` / `.N:`). Names are KOI8-R.
Read-only.

## StuffIt

```text
load "1.1 System Disk.sit"
ls /
```

StuffIt data forks are extracted as child files and then passed through Disk
Copy/MFS/HFS detection. The built-in decoder handles the LZ+Huffman method 13
used by early Macintosh System disks; stored (method 0) entries are also
handled. Resource forks, encrypted entries and newer StuffIt 5 methods are not
exposed.

## Disk Copy 4.2

```text
load "System Disk.image"
ls /
```

Disk Copy 4.2 images have an 84-byte header, the raw volume and an optional tag
area. The wrapper is exposed as a child volume, so MFS/HFS detection runs on the
raw data automatically. Real System 1.1 `System Disk.image` has been validated.

## MFS

```text
load mfs_sample.img
ls /
export out/
```

MFS is the flat 400K floppy filesystem from the original Macintosh. The reader
checks the `D2D7` signature at block 2 and supports:

- 512-byte container blocks;
- variable-length directory records in the directory blocks;
- allocation block chains from the packed 12-bit VABM;
- data forks and exact logical lengths.

Finder folders are metadata only: MFS is flat, so all files are exposed at the
root. Resource forks are not exposed and MFS has no POSIX permissions.


## CP/M

```text
load cpm_sample.dsk
ls /
export out/
```

CP/M has no filesystem magic and does not store its disk geometry. The plugin
tries a small table of common geometries and validates the directory, so
`.dsk`/`.cpm` images should normally auto-detect:

- `ibm-3740` вЂ” 8" SSSD, 128-byte sectors, 26 sectors/track, 1 KiB blocks;
- `cpm-2k-40t` / `cpm-2k-210t` вЂ” 2 KiB blocks, 8-bit and 16-bit block pointers;
- `z80pack-hd`, `4mb-hd`, `sdcard`, `pcw`, `osborne1`.

Supported reader features:

- 32-byte directory entries, 8.3 names and user areas;
- 8-bit and 16-bit allocation block pointers;
- CP/M sector skew tables (`skew` and explicit tables for common formats);
- multiple logical extents per physical directory entry;
- data-only files; CP/M has no directories, symlinks or POSIX permissions.

User area 0 is exposed at the root. Other user areas appear as `uNN`
directories (`u01`, `u02`, ...).

The reader also supports an explicit geometry through
`new CpmReader(data, new CpmGeometry(...))`; this is useful for custom CP/M
formats that are not in the candidate table.

The plugin is read-only for arbitrary images. `store` can rebuild a fresh
standard `ibm-3740` image (77T/26S/128B, 1 KiB blocks) from a flat root tree.
`FsType` stays `Unknown` at the core level; the loaded filesystem is identified
by the plugin format `cpm`.

## Samples

- Validation disks: cpmtools test image `CPM QC.dmk` (CP/M), TRS-80/CoCo dumps (e.g. `Robert Rhythm`), ImageDisk `DISKUTIL IMPORTANT.imd`, WOZ/SCP ProDOS images, RT-11 v5.3 `rtv53_rl.dsk`, ZX Spectrum TR-DOS `.trd`, ANDOS `ANDOS.IMG`, MicroDOS/MKDOS `bk-mkdos-chekit.img`, NORTON `norton-102.bkd`, NORD 3.5 `nord-1.bkd` and NORD 2.11 `nord-bk10-v211.bkd`. Each format has its own test (`DmkCpmTests`, `CocoDosTests`, `WozTests`, `ScpTests`, `Rt11Tests`, `TrDosTests`, `AndosTests`, `MicrodosTests`, `NordTests`, ...).

## QNX4

- `fs.qnx4` (aliases `qnx4fs`, `qnx-4`, `qnx`), read/write, in `Qnx4Reader.cs`, `Qnx4Writer.cs`, `Qnx4FilesystemPlugin.cs`; docs: `docs/qnx4.md`.
- Fixtures: `qnx4-sample.img.gz` (long names, symlinks) and `qnx4-floppy.img.gz` (hard links, long directory); validated with `chkfs` 0.3b and `dissect.qnxfs`.

## QNX6

- `fs.qnx6` (aliases `qnx6fs`, `qnx-6`, `power-safe`, `qnx-neutrino`), read/write, in `Qnx6Reader.cs`, `Qnx6Writer.cs`, `Qnx6FilesystemPlugin.cs`; docs: `docs/qnx6.md`.
- Reader supports LE/BE, standard and MMI profiles, 512..4096 byte blocks and indirect trees up to 5 levels; writer emits standard-profile fresh images with selectable blocksize/endianness.
- Fixtures: `qnx6-le.img.gz` and `qnx6-be.img.gz` (real big/little-endian images with long names, symlinks and nested directories); validated with `dissect.qnxfs`, an independent Python structural verifier and `qnx6ro` `gen_qnx6.py`.

## QNX EFS / ETFS

- `fs.qnxefs` (aliases `qnx-efs`, `qnxefs`, `f3s`, `qnx-flash-efs`) and `fs.qnxetfs` (aliases `qnx-etfs`, `qnxetfs`, `etfs`), read/write, in `QnxEfsReader/Writer/FilesystemPlugin.cs` and `QnxEtfsReader/Writer/FilesystemPlugin.cs`; docs: `docs/qnxefs.md`, `docs/qnxetfs.md`.
- EFS: raw NOR flash, little/big-endian, multi-partition scan, unit/logical mapping, COW supersede chains, extents; ETFS: page+16-byte transaction replay, `.filetable`, extension names, reserved fids hidden.
- Fixtures: real QNX EFS image + tar, synthetic LE/BE multi-partition EFS, real QNX ETFS image + tar, transaction replay image. Writers validated with qnxmount parsers and CLI round-trips.

## OS/2 HPFS

- `fs.hpfs` (aliases `os2-hpfs`, `os2hpfs`, `ibm-hpfs`, `hpfs2`), read/write, in `HpfsFormat.cs`, `HpfsReader.cs`, `HpfsWriter.cs`, `HpfsFilesystemPlugin.cs`; docs: `docs/hpfs.md`.
- Reader: boot/super/spare blocks, hotfix remapping, band allocation bitmaps, resident and external EAs (UID/GID/MODE/DEV/SYMLINK and extra xattrs), FNODE/ALSEC extent trees, multi-level directory B+trees, CP437/UTF-8 names.
- Writer: fresh v2 volume with valid checksums, bitmaps, hotfix map/spares, CP437 code page, directory band, balanced directory B-trees, contiguous file extents and explicit EAs; options `hpfs.label` and `hpfs.blocks`.
- Fixture: `hpfsutils-sample.img.gz` (32 MiB image made with `hpfsutils` `mkhpfs` + `hpfsimg`); writer images validated with `fst 0.5b check` (0 errors) and `inspect`.

## Amiga PFS3 / PFS2 and RDB

- `fs.pfs3` (aliases `pfs`, `pfs2`, `pfs-3`, `amiga-pfs`, `professional-file-system`), read/write, in `Pfs3Format.cs`, `Pfs3Reader.cs`, `Pfs3Writer.cs`, `Pfs3FilesystemPlugin.cs`; `image.amiga-rdb` (aliases `rdb`, `amiga-rdb`, `amigahdd`, `amiga-partition-table`) in `AmigaRdb.cs`, `AmigaRdbImagePlugin.cs`; docs: `docs/pfs3.md`.
- Reader: `PFS\1`, `PFS\2`, `AFS\1`, `muAF`, `muPF`; 512-byte data sectors with 1024/2048/4096 reserved blocks; small and `MODE_SUPERINDEX` anode indexes; split/non-split anodes; directory extension fields (UID/GID/fsizex), long names up to 107 bytes, soft/hard links, timestamps and protection bits; raw partitions and RDB/HDF containers.
- RDB plugin exposes `PART` partitions lazily as child images (offset/size/DOS type/geometry), leaving nested detection to PFS3, Amiga SFS, OS-9 and FFS/OFS plugins.
- Writer: fresh volume with boot block, rootblock + reserved bitmap, rootblock extension, bitmap/anode indexes and blocks, directory blocks, contiguous file extents, options `pfs3.name`, `pfs3.type` (`pfs1`/`pfs2`/`afs`/`muaf`/`mupfs`), `pfs3.reserved-blksize`, `pfs3.blocks`.
- Fixtures: `small.hdf.gz` (320 KiB `TestVol`, `DH0`) and `pfs.hdf.gz` (8 MiB real PFS3AIO volume, `PDH0`); validated with the Rust `pfs3` CLI from `metaneutrons/pfs3` (`info`/`ls`/`cat`/`check`).

## Amiga Smart File System (SFS\0 / SFS\2)

- `fs.amiga-sfs` (format `amiga-sfs`, aliases `smart-sfs`, `amiga-sfs`, `amiga-sfs0`, `sfs0`, `sfs-0`, `sfs-v3`, `smartfilesystem`, `smart-filesystem`; extension `sfs`/`sfs0`), read/write, and `fs.sfs2` (format `sfs2`, aliases `sfs2`, `sfs-2`, `amiga-sfs2`, `morphos-sfs`, `morphos`, `sfs-v4`, `smartfilesystem2`; extension `sfs2`), read/write, in `SfsFormat.cs`, `SfsReader.cs`, `SfsWriter.cs`, `AmigaSfsFilesystemPlugin.cs`, `AmigaSfs2FilesystemPlugin.cs`; docs: `docs/amiga-sfs.md`. Note: `fs.sfs` / alias `sfs` belongs to ucore Simple FS.
- Reader: classic `SFS\0` v3 and `SFS\2` v4, raw partitions and RDB (`image.amiga-rdb`) HDFs; 512..32768-byte blocks, 32-bit/48-bit sizes, multi-block `OBJC` directories, `HTAB` hash chains, multi-level extent B-tree (`BNDC`), soft links (`SLNK`), Latin-1 names up to 107 bytes, comments as `user.sfs.comment`, UID/GID/protection mapping, Amiga 1978 timestamps; root-block fallback, cycle/depth guards, partial/incomplete reads for damaged files/directories.
- Writer: fresh clean volume (root copies, 32-block `ADMC` admin areas, bitmap, multi-block containers, hash tables, multi-level `NDC ` object-node trees and balanced `BNDC` extent B-trees); options `name`, `blocksize` (512..32768), `blocks`, `recycled` (default true), `case-sensitive`; FsSize exact or auto 4 MiB+; files/directories/soft links, UID/GID, mode mapping, comments, long Latin-1 names; rejects devices/FIFO/socket, invalid names/options/sizes, duplicates, targets/comments too long.
- Fixtures: `sfs0-sample.img.gz` (4 MiB, 512-byte blocks), `sfs2-sample.img.gz` (4 MiB, 1024-byte blocks) independently built by `tools/checkers/sfs/sfs_tool.py`, plus real `sfs2-rdb.hdf.gz` (`DH0`, SFS\2, amidisk). Checker and `amidisk` strict deep check validated fixtures and C# writer images at 512/1024/4096-byte blocks and a 6050-file/2200-extent 3-level tree/multi-admin volume; `AmigaSfsTests.cs` has 14 tests.

## RedoxFS (Redox OS)

- `fs.redoxfs` (format `redoxfs`, aliases `redox`, `redox-os`, `redoxos`, `rfs`; extensions `redoxfs`, `rfs`), read/write, in `RedoxFsFormat.cs`, `RedoxFsReader.cs`, `RedoxFsWriter.cs`, `RedoxFsFilesystemPlugin.cs`; docs: `docs/redoxfs.md`.
- Reader: scans the 256-block header ring and picks the highest generation (SeaHash header hash); optional reserved bootloader prefix; 4096-byte blocks; 4-level global object tree with full flags; SeaHash-verified block pointers; H-tree directories (`DirList` layout with count at 4092 and length at 4094, `HTreeNode` 204×20-byte entries); inline and record-based files/symlinks; null/sparse records; LZ4-compressed records; Unix metadata, UID/GID/mode, timestamps, hardlink identities, object type/accounting checks; damaged structures yield bounded partial/empty results with `IsComplete=false`.
- Writer: fresh v8 volume (headers gen 0/1 at blocks 0/1, fixed tree/alloc/root blocks 257..261, dynamic blocks from 262, one positive alloc-log free range); options `redoxfs.blocks` (0=auto, min 4 MiB in 4 MiB steps), `redoxfs.uuid` (32 hex digits, optional hyphens, empty = random); inline files <3968 bytes, record level 5 files / level 0 symlinks with power-of-two block levels, level-1 record tables for records 128+, hash-sorted DirList leaves and balanced multi-level HTrees, hardlinks sharing one TreePtr/link count; UTF-8 names ≤252 bytes without NUL/`:`/`/`/`.`/`..`; rejects devices/FIFO/socket, duplicates, bad UUID/blocks/size, empty/too-long symlink targets (>512 KiB); writer uncompressed.
- Fixtures: `redoxfs-sample.img.gz` (independent Python builder) and `redoxfs-real.img.gz` (real official `redoxfs-ar` 0.9.1 image with compressed records and HTree). Independent checker `tools/checkers/redoxfs/redoxfs_tool.py` validates both and writer outputs; official `redoxfs-clone` opened/cloned our writer outputs (full tree, 4 MiB; 16,777,217-byte file level-1 table to 32 MiB) and independent fixture. `RedoxFsTests.cs` 8 tests.

## NILFS2 (Linux log-structured filesystem)

- `fs.nilfs2` (format `nilfs2`, aliases `nilfs-2`, `linux-nilfs2`; extension `nilfs2`; alias `nilfs` reserved for original NILFS v1), read/write, in `Nilfs2Format.cs`, `Nilfs2Reader.cs`, `Nilfs2Writer.cs`, `Nilfs2FilesystemPlugin.cs`; docs: `docs/nilfs2.md`.
- Reader: revision 2, 1..64 KiB blocks, primary/secondary superblocks with raw crc32_le checksums, clean super-root via `s_last_pseg`/`s_last_seq`, fallback segment scan for the newest valid super root, segment summary/data/super-root CRCs, DAT virtual-to-physical translation with lifetimes, palloc metadata files (checkpoint, ifile, sufile, DAT), direct and multi-level B-tree inode maps, directories, files, symlinks, char/block devices, FIFO/socket, UID/GID/mode, ctime/mtime seconds+nanoseconds, hardlink identities, root/directory identities; corrupt structures report `IsComplete=false`, missing valid super root throws; no dirty-log replay/snapshot mount/xattrs.
- Writer: fresh clean single-checkpoint (`cno=1`) log across one or more full segments (`LOGBGN`/`LOGEND|SR`, packed segment summaries, super root, DAT palloc and B-tree blocks, checkpoint/ifile/sufile metadata, both superblocks); options `block-size` (1024/2048/4096), `blocks-per-segment` (power of two 16..65536, 0=auto), `label` (<=80 bytes), `uuid` (32 hex digits); FsSize multiple of 4096 or auto (at least 16 segments, reserved next segment); files/directories/symlinks/char/block devices/FIFO/socket, hardlinks, UTF-8 names up to 255 bytes; rejects xattrs, empty/oversized (>512 KiB) symlink targets, invalid names/options/UUID/label/sizes, depth >64.
- Fixtures: real `mkfs.nilfs2` (nilfs-utils 2.2.11) empty images `nilfs2-mkfs.img.gz` (4096-byte blocks) and `nilfs2-mkfs-1k.img.gz` (1024-byte blocks), and independent `nilfs2-sample.img.gz` (8 MiB, 4096-byte blocks, 3.5 MB level-3 B-tree file, dirs, symlink, devices, FIFO/socket, hardlinks) built/checked by `tools/checkers/nilfs2/nilfs2_tool.py`. `nilfs-tune -l` reads everything; official `dumpseg` parses our segment summaries, finfo/binfo and DAT B-tree node records; Python checker validates writer outputs at 1024/2048/4096-byte blocks and a 16 MiB level-3 B-tree image. No kernel `nilfs2` module/`fsck.nilfs2` in WSL, so mount checks were not possible. `Nilfs2Tests.cs` 8 tests.

## OS-9 RBF (6809 / 68k / OS-9000)

- `fs.os9` (aliases `rbf`, `os9rbf`, `os-9`, `coco-os9`, `os9-68k`, `os-9000`, `os9k`), read/write (writer is 6809 layout; reader supports all listed variants), in `Os9Rbf{Reader,Writer,FilesystemPlugin}.cs`; docs: `docs/os9.md`.
- Reader: OS-9/6809 (256-byte sectors, Config/CoCo half-sector layout), OS-9/68k (256..4096-byte sectors, 28-byte names + 32-bit FD LSNs, `DD_LSNSIZE`/sync), OS-9000 big/little-endian (ID block, FD rings, small files, 43-char names), PC boot sector and MBR partitions; RDB partitions can be passed directly or through `image.amiga-rdb`.
- Fixtures: `os9-test.os9` (ToolShed), `os9-68k-512.img.gz`, `os9k-le-512.img.gz`, `os9k-be-1024.img.gz` (generated with `os9-rbf-handler` `rbftool`/`rbfcheck`, all `no errors`).

## Amstrad CPC AMSDOS / DSK

- `fs.amsdos` (aliases `amsdos`, `cpc`, `cpc-amsdos`, `amsdos-dsk`, `cpc-dsk`), read/write, in `CpcDskImage.cs`, `AmsdosFormat.cs`, `AmsdosReader.cs`, `AmsdosWriter.cs`, `AmsdosFilesystemPlugin.cs`; docs: `docs/amsdos.md`.
- Reader: CPCEMU standard/Extended DSK containers (sector-ID lookup, interleaved tracks, mixed sizes), raw 40T x 1S x 9S x 512B DATA/SYSTEM disks and logical volumes; DATA (`C1..C9`, 180 blocks) and SYSTEM (`41..49`, 2 reserved tracks, 171 blocks) layouts; 64-entry CP/M directory with 16 KiB extents; 8.3 names, user areas `uNN`, read-only/hidden attributes; 128-byte AMSDOS header validation/stripping with type/load/exec/hidden xattrs (`user.amsdos.*`).
- Writer: fresh Extended DSK (194,816 bytes, 40T/1S/9S x 512B, interleaved IDs like real CPC disks) with DATA or SYSTEM layout (`amsdos.format`), raw files padded with `0x1A` to 128-byte records, regenerated AMSDOS headers from `user.amsdos.type`/`load`/`exec`, hidden attribute and mode-derived read-only flag; up to 64 directory entries and 178/169 data blocks; flat root, uppercase 8.3 names, non-empty files only.
- Fixtures: real `robot.dsk.gz` (DATA, 10 files) and `cpm22.dsk.gz` (SYSTEM, 24 files); validated against the independent Python CPC-DISK `cpc_dsk` reader/writer (`list`/`read`, exact payload SHA-256 for all files and `cpc-dsk write` compatibility).

## AtheOS / Syllable AFS

- `fs.afs` (aliases `afs`, `atheos-afs`, `syllable-afs`, `atheos`, `syllable`), read/write, in `AfsFormat.cs`, `AfsBTree.cs`, `AfsReader.cs`, `AfsWriter.cs`, `AfsFilesystemPlugin.cs`; docs: `docs/afs.md`.
- Reader: superblock at byte 1024 (fallback byte 0), magic `AFS1`/`0xdd121031`/`0x15b6830e`, little/big-endian, 1024..8192-byte blocks, allocation bitmaps, 2048-block journal replay in memory, 240-byte inodes, direct/indirect/double-indirect streams, B+tree directories (multi-level, linked leaves), SmallData and attribute-directory xattrs, symlinks/FIFO mode bits, UID/GID/mode/timestamps (µs).
- Writer: fresh 1024-byte-block AFS volume (root/index/deleted inodes sequential below 65540 blocks, group-8 blocks 0..2 above), clean journal, allocation bitmaps, balanced multi-level directory B+trees, direct data runs (split across groups), SmallData or attribute-directory xattrs, root xattrs, symlinks/FIFO; options `afs.name` (≤31 UTF-8 bytes), `afs.blocks` (default 4096, min 3000, max 98304, auto-grows); `FsSize` exact/multiple of 1024. Supports full directory trees; rejects devices/sockets, invalid names/xattrs, >2^31-1 IDs, depth >64.
- Fixtures: `afs-blank.img.gz` (official Syllable `afs_initialize` layout, 4096 blocks) and `afs-sample.img.gz` (writer output validated byte-for-byte with an independent GRUB Legacy `fsys_afs` extractor; 3300-file 3-level tree also oracle-validated).

## Plan 9 kfs

- `fs.kfs` (aliases `kfs`, `plan9-kfs`, `plan9`, `p9-kfs`), read/write, in `KfsFormat.cs`, `KfsReader.cs`, `KfsWriter.cs`, `KfsFilesystemPlugin.cs`; docs: `docs/kfs.md`.
- Reader: block 0 `kfs wren device` note with RBUFSIZE (512..16384, multiple of 512), block 1 `Superb` (fstart/fsize/tfree/qidgen/fsok and `Fbuf` free-list cache with `Tfree` continuation blocks), block 2 root `Dentry`, 88-byte `Dentry` records, `Tdir`/`Tfile`/`Tind1`/`Tind2` tags with qid paths, directories scanned until a zero block, direct + single/double indirect streams with sparse holes, UID/GID (16-bit, `0xFFFF` = -1), permission bits and atime/mtime.
- Writer: fresh dense kfs volumes (clean `fsok=1`), block 0 note, root in block 2, directory data blocks, 88-byte `Dentry` entries (no `.`/`..`), single/double indirect blocks, descending free-list builder matching `superream`/`addfree` including continuation blocks, `qidgen` covering assigned qids; options `kfs.bufsize` (default 4096) and `kfs.blocks` (`0` = from `FsSize` or content+slack; auto minimum 256 blocks); files/directories only, names <=27 UTF-8 bytes with bytes >0x20 (no `/`), IDs 0..65534 plus `uint.MaxValue` sentinel; rejects symlinks/devices/FIFO/socket, invalid names/owners, depth >64 and too-small volumes.
- Fixture: `kfs-sample.img.gz` (independently built by `F:\NYAFS\temp\plan9\kfs_tool.py`: 1024x1024 bytes, nested tree, 300000-byte double-indirect file, free-list continuation chain); the same Python checker validates writer output at 4096-byte (single indirect) and 512-byte (double indirect) blocks with exact SHA-256 and block accounting.

## Plan 9 Fossil

- `fs.fossil` (aliases `fossil`, `plan9-fossil`, `p9-fossil`, `plan9`, `venti-fossil`), read/write, in `FossilFormat.cs`, `FossilReader.cs`, `FossilWriter.cs`, `FossilFilesystemPlugin.cs`; docs: `docs/fossil.md`.
- Reader: 128 KiB disk header, single superblock, 14-byte block labels (state/type/epoch/close/tag), \(512..57344\)-byte blocks, local 40-byte entries with score pointer trees (depth 0..7, `vtZeroScore` padding), 12-byte MetaBlocks with sorted version-9 DirEntry records, root holder/wrapper streams, directory source slot validation, uid/gid string parsing, mode/timestamps, active-tree completeness.
- Writer: fresh epoch-1 Fossil volume in `flfmt` layout (header/super/label/data partition formula, local BtData/BtDir blocks with unique tags >=32, root holder tagged `RootTag`, root wrapper with source/meta/root-meta entries, MetaBlocks with version-9 DirEntry records sorted by UTF-8 bytes, pointer blocks padded with `vtZeroScore`); options `fossil.blocksize` (default 8192), `fossil.blocks` (`0` = from FsSize or auto-grow), `fossil.label` (default `vfs`); files/directories only, names <=4096 UTF-8 bytes (no `/`/NUL, spaces allowed), any 32-bit owners stored as decimal strings; rejects symlinks/devices/FIFO/socket, invalid names/options, depth >64 and too-small volumes.
- Fixture: `fossil-sample.img.gz` (independently built by `F:\NYAFS\temp\plan9\fossil_tool.py`: 400x4096, depth-2 900000-byte file, nested dirs, 3 MetaBlock groups, 233 used/130 free data blocks); the independent Python `check.c`-style walker validates both the fixture and C# writer outputs (4096/8192 blocks, depth-2 file, 500-entry multi-MetaBlock directory) with exact SHA-256 and leak/accounting checks.

## SGI IRIX EFS

- `fs.sgi-efs` (aliases `irix-efs`, `irix`, `sgi`, `efs-irix`, `irix5-efs`; separate from rCore `fs.efs`), read/write, in `SgiEfs{Format,Reader,Writer,FilesystemPlugin}.cs`; docs: `docs/sgi-efs.md`.
- Reader: raw EFS partitions and SGI volume-header images (partition types 5/7), 512-byte blocks, old/new superblock magic + SGI checksum, block bitmap, multi-cylinder-group inode tables, direct and indirect extent trees, multi-block directories, inline/remote symlinks, char/block devices (old/new dev), FIFO/socket, UID/GID/mode/times/hardlink identity.
- Writer: fresh one-CG volume (superblock at block 1, bitmap at block 2, inode table, contiguous extents split at 248 blocks, automatic indirect extents above 12, multi-block directories, UTF-8 names to 255 bytes, all item types); options `efs.name`/`pack`/`blocks`/`sectors`/`heads`.
- Fixture: `cobalt-webservers.img.gz` (real SGI CD, 23,465,984 bytes, 5 CGs, 40032 blocks, nested `pcp_web` tree); validated with `efsextract` (real CD list/extract and writer images wrapped in a synthetic SGI volume header; exact SHA-256 for 300,000-byte and 2,000,000-byte indirect files).

## OpenVMS Files-11 ODS-2

- `fs.ods2` (aliases `ods2`, `files11-ods2`, `files-11-ods2`, `openvms`, `vms`, `ods-2`), read/write, in `Ods2Format.cs`, `Ods2Reader.cs`, `Ods2Writer.cs`, `Ods2FilesystemPlugin.cs`; docs: `docs/ods2.md`.
- Reader: 512-byte blocks, primary/secondary home blocks with additive checksums (`DECFILE11B`), backup index header, index file bitmap, file headers with checksum, offsets, ident (20+66-byte name fields), VMS time and formats 1-3 retrieval pointers, extension-header chain, packed variable-length directory records with version collapse, storage bitmap; files 1..5 hidden in root.
- Writer: fresh ODS-2 volume (boot, home/backup, backup index header, index bitmap, header table starting at file #1, `BITMAP.SYS` SCB + free bitmap, MFD + packed directories, contiguous extents in format-3 pointers); options `ods2.name`, `ods2.blocks`, `ods2.maxfiles`; ASCII names `[A-Za-z0-9$_-]` with one optional dot, 16-bit owner member/group, VMS protection nibbles and times, files/directories only; rejects symlinks/devices/FIFO/socket, reserved names, duplicates, invalid options/names and depth >64.
- Fixture: `ods2-sample.img.gz` (independently built by `tools/checkers/ods2/ods2_tool.py`: 512x512 bytes, 64 maxfiles, nested `DEEP/SUB`, read-only file and 100000-byte file); checker validates fixture and C# writer output; WSL `ods2` 1.3 mounted/listed both and copied LF-terminated text.

## DragonFly BSD HAMMER (HAMMER1)

- `fs.hammer1` (format `hammer1`, aliases `hammer1`, `hammer`, `dragonfly-hammer`, `dfly-hammer`, `h1`, `dragonfly-hammer1`; extension `hammer1`), read/write, in `Hammer1Format.cs`, `Hammer1Reader.cs`, `Hammer1Writer.cs`, `Hammer1FilesystemPlugin.cs`; docs: `docs/hammer1.md`.
- Format: 16 KiB buffers, 8 MiB big-blocks, 64-bit zone addresses (8..11 direct zone-2 translated via `vol_buf_beg=0x88000`); volume header (signature `0xC8414D4DC5523031`, version 7, fstype UUID, boot/mem/buf offsets, 16 block maps with CRCs, 128-entry undo array); zone-4 layer-1/layer-2 freemap big-blocks; UNDO FIFO dummy records (512-byte head/tail, CRC = CRC(head[0..11]) XOR CRC(rest)); 4 KiB B-Tree nodes with CRC, parent pointers, 63 leaf/62 internal 64-byte elements, root min/max boundary elements, sorted by `(localization,obj_id,rec_type,key,create_tid)`; records: INODE (128-byte inode data, CRC over 112 bytes without mtime/atime, uid/gid UUID+12, inline symlink<=24), PFS (292 bytes), DIRENTRY (16-byte header+name, loc 1 with cap DIR_LOCAL_INO|DIRHASH_ALG1, namekey1 = `(crc32(name)&0x7fffffff)<<32`), DATA (end-offset key, 16 KiB chunks, zone10 large/zone11 small), FIX key1 for long symlinks; hardlinks shared obj_id + nlinks; devices/FIFO/socket.
- Reader: byte[]/store-backed; validates volume signature/fstype/geometry/optional volume CRC; walks B-Tree verifying node CRC/parent pointers/record CRCs (CRC32C v7, CRC32 fallback v1..6); collects active PFS0 records, reconstructs inodes, sorted directories, data chunks, symlinks, devices/FIFO/socket, hardlink identities/link counts, timestamps; corrupt/missing children set `IsComplete=false`; corrupt root node/inode throws; single volume/PFS0, no history/snapshots/undo replay/xattrs.
- Writer: fresh 64..512 MiB v7 volume in memory (`RawStream`/inherited `WriteFsTo`); options `hammer1.label` (default HAMMER, <=63 bytes), `hammer1.size` (0=FsSize or 64 MiB), `hammer1.undo` (0=8 MiB; 8..1024 MiB); layout layer1/layer2/undo block(s)/one 8 MiB B-tree block/one meta block/optional large+small data blocks; writes CRC-valid block maps, layer maps, dummy UNDO FIFO records, B-Tree leaves/internal tree (<=2048 nodes), inode/PFS/direntry/DATA/FIX records with CRC32C and tid `0x100000001`; supports files/dirs/symlinks/devices/FIFO/socket/hardlinks; rejects xattrs, invalid/duplicate/long names, invalid symlink targets, directory/mismatched hardlinks, bad options/sizes/undo, content exceeding 8 MiB per zone, depth>64.
- Fixtures: `hammer1-empty-64m.img.gz` (real `newfs_hammer -f -u 8m -L TEST` 64 MiB image, 249 KiB gz) and `hammer1-independent.img.gz` (Python `gen`: 64 MiB populated tree with 17 root entries, 40-entry dir, 40 KB file across large/small zones, UTF-8/long names, short+long symlinks, hardlink, devices/FIFO/socket). Independent checker/generator `tools/checkers/hammer1/hammer1_tool.py` (`check`, `gen`) validates volume/geometry/block-map CRCs (tolerating newfs stale next_offset CRCs), layer1/layer2, UNDO FIFO CRCs, B-Tree CRCs/sort/parents, all record types, hardlink counts, symlinks/devices, SHA-256. Real `hammer show` and `hammer checkmap` (kusumi/lh1) report fixtures and C# writer full-tree output clean (all G flags, no errors). No kernel/FUSE mount oracle (`mount_hammer` mount syscall stubbed). `Hammer1Tests.cs` 7 tests.

## DragonFly BSD HAMMER2

- `fs.hammer2` (format `hammer2`, aliases `hammer2`, `h2`, `dragonfly-hammer2`, `dfly-hammer2`, `dfly-h2`; extension `hammer2`), read/write, in `Hammer2Format.cs`, `Hammer2Reader.cs`, `Hammer2Writer.cs`, `Hammer2FilesystemPlugin.cs`; docs: `docs/hammer2.md`.
- Format: 512-byte sectors grouped in 64 KiB topology blocks; four 2 GiB zones with 64 KiB volume header copies at 0/2/4/6 GiB (magic `0x48414d3205172011`, version 2, CRC32C sector0/sector1/full header, mirror_tid selection, `volu_loff[0]=0`, `volu_loff[1..63]=-1`); boot 64 MiB + aux 256 MiB + allocations from 0x14400000; 128-byte blockrefs (type/methods/key/keybits/data_off radix/check XXHASH64/CRC32C/SHA192/FREEMAP); 1024-byte inodes (embedded <=512-byte direct data, dir blockrefs, compression algo, UUID uid/gid, microsecond timestamps, hardlink nlinks); super-root -> PFS roots (`PFSROOT`, MASTER); directory entries stored as separate DIRENT blockrefs keyed by 64-bit HAMMER2 dirhash with inline <=64-byte names or 1 KiB long-name blocks; 64 KiB data chunks, LZ4 (4-byte compressed length + block) and zlib compression, autozero, indirect 4/32-entry blockref trees; 32 KiB freemap leaves with 2-bit/16 KiB states.
- Reader: works over sparse/random-access `ImageData`/`IRandomAccessStore`; scans four volume header copies and picks highest valid `mirror_tid`; mounts `DATA` PFS else first non-`LOCAL` else first; BFS directory/inode discovery with hardlink resolution across directories; verifies blockref checks; decodes inline/long names, embedded/extent data, LZ4/zlib/autozero; exposes metadata, symlinks, devices, FIFO/socket, hardlinks; corrupt data/entries set `IsComplete=false`, missing header/super-root/PFS throws.
- Writer: streaming only (`SupportsStreaming`, `WriteFsTo`; `WriteFs` throws because min volume is 8 GiB); options `hammer2.label` (default `DATA`), `hammer2.size` (>=8 GiB, multiple of 8 MiB; 0 = `FsSize`/8 GiB); writes four identical headers, super-root + PFS root, 32 KiB freemap, sequential aligned allocations from 0x14400000 (content must fit first 1 GiB zone); supports files/dirs/symlinks/devices/FIFO/socket/3-way+ hardlinks, <=512 embedded, 64 KiB extents + indirect trees, long names >64; uncompressed data with XXHASH64 checks; rejects xattrs, bad/duplicate/long names, invalid symlink targets, directory hardlinks, bad options/sizes, depth >64, non-seekable streams.
- Fixtures: real `makefs -t hammer2` (kusumi/makefs) 8 GiB images `hammer2-makefs.sparse.gz` (none), `hammer2-makefs-lz4.sparse.gz` (LZ4), `hammer2-makefs-zlib.sparse.gz` (zlib), plus independent Python builder `hammer2-independent.sparse.gz`. They use a compact `H2SP1` sparse-page format (gzip-wrapped) because HAMMER2 is >=8 GiB and almost entirely holes; reader works without materializing.
- Checker/tool: `tools/checkers/hammer2/hammer2_tool.py` (`pack`, `unpack`, `check` for raw/sparse/gz, independent `gen`) validates header CRCs/geometry/`volu_loff`, PFS/super-root, blockref checks, inode metadata, dirents/inline+long names, data/LZ4/zlib decompression, hardlink counts, freemap and SHA-256. Real `fsck_hammer2` (kusumi/lh1) reports fixtures and C# writer 8 GiB/16 GiB outputs clean (`rc=0`), `hammer2 show` parses writer output, Python checker reports `RESULT: OK`; no DragonFly kernel mount oracle available. `Hammer2Tests.cs` 9 tests.

## OpenVMS ODS-5 / VMS EFS

- `fs.ods5` (format `ods5`, aliases `ods-5`, `files-11-ods5`, `vms-ods5`, `openvms-ods5`, `vms-efs`, `openvms-efs`, `efs-vms`; extension `ods5`), read/write, in `Ods5Format.cs`, `Ods5Reader.cs`, `Ods5Writer.cs`, `Ods5FilesystemPlugin.cs`; docs: `docs/ods5.md`. VMS EFS = Extended File Specifications built on ODS-5 (not a separate filesystem; unrelated to easy-fs/SGI EFS).
- Reader: ODS-5 level-5 home blocks (`0x0501`), level-5 file headers with 324-byte FI5 ident records (`control` ODS-2/ISO Latin-1/UCS-2, `namelen`, dates), FI5 at word 40 and map at word 202, level-2 header fallback, directory flags name types (`0/1/3`) and case-insensitive version collapse, names up to 236 bytes, deep dirs, hardlinks via `HARDLINKS` volume characteristic and header `linkcount`, symbolic link special files (`fileorg=4`, `rattrib=5`, Latin-1 target), format 1-3 extents, extension-header chains, storage/index bitmaps, VMS timestamps; unsupported specials/malformed records mark `IsComplete=false`; secondary home fallback.
- Writer: fresh ODS-5 volume (boot, primary/backup level-5 home/backup index header, index bitmap, header table, `BITMAP.SYS` level-5 SCB, MFD/user dirs, contiguous format-3 extents); options `ods5.name`, `ods5.blocks`, `ods5.maxfiles`; names encoded as ODS-2 when fitting 39.39 grammar, else ISO Latin-1 or UCS-2, preserving case; supports files, directories, symlinks (Latin-1 targets <=512 KiB) and hardlinks (`HARDLINKS` characteristic + linkcount); rejects devices/FIFO/socket, xattrs, invalid characters/names/duplicates, reserved root names, bad options/sizes/label and depth >64.
- Fixture: `NyaFsTests/Fixtures/ods5/ods5-sample.img.gz` (1 MiB, `ODS5FIX`, 128 maxfiles) independently built/checked by `tools/checkers/ods5/ods5_tool.py` (mixed/long/Latin-1/UCS-2 names, symlink, hardlinks, dotted/deep dirs, 60-entry dir, 200000-byte file); C# writer output also passes the Python checker. Structures cross-checked against Linux `linux-ods5` headers (`ods5_fs.h`); no real OpenVMS/ODS-5 disk or mount oracle was available. `Ods5Tests.cs` 6 tests.

## RSX-11M Files-11 ODS-1

- `fs.ods1` (aliases `ods1`, `files11-ods1`, `files-11-ods1`, `rsx-11m`, `rsx11m`, `rsx11`, `ods-1`), read/write, in `Ods1Format.cs`, `Ods1Reader.cs`, `Ods1Writer.cs`, `Ods1FilesystemPlugin.cs`; docs: `docs/ods1.md`.
- Reader: 512-byte blocks, home block at LBN 1 (checksum1/2, `DECFILE11A`, 12-character volume name, creation date), index bitmap + direct header lookup, fixed 46-byte header + 46-byte RADIX-50 ident (`NAME` 9 chars, type 3 chars, dates) + 32-byte UFAT (`EndBlock`/`FirstFree`/`HiBlock`), 1+3 retrieval pointers (`[lbn_hi][count-1][lbn_lo][lbn_mid]`), extension-header chain, 16-byte directory entries with version collapse (empty RSX filler slots with file number > maxFiles ignored), root MFD + `NAME.DIR` UFDs/files, default protection mapped to 0755/0644.
- Writer: fresh layout (home LBN 1, index bitmap LBN 2, headers from `2 + ibmapSize`, modelled `BITMAP.SYS` SCB + bitmap, MFD, contiguous data); options `ods1.name` (1..12 ASCII), `ods1.blocks` (<=65535 blocks), `ods1.maxfiles`; names normalised to upper-case RADIX-50 (base <=9, type <=3), 8-bit UIC, default protection `0xE000`, ASCII dates with RSX Y2K overflow year encoding, at most 102 retrieval pointers (26112 blocks) per file/dir; files/directories only; rejects invalid names/options/owners, reserved names and depth >64.
- Fixture: `ods1-sample.img.gz` (independently built by `tools/checkers/ods1/ods1_tool.py`: 1024x512 bytes, maxfiles 64, `001001`/`200200` UFDs, nested `SUB`, empty file and 300000-byte three-pointer file); checker validates fixture, C# writer output and real RSX-11M 4.0 `rsxm32.dsk` (with `--no-bitmap-strict`); `RsxLst info/dir/copyfrom` reads the C# writer volume.

## Xbox FATX

- `fs.fatx` (aliases `fatx`, `xbox-fatx`, `xbox`, `fatx-xbox`), read/write, in `FatxFormat.cs`, `FatxReader.cs`, `FatxWriter.cs`, `FatxFilesystemPlugin.cs`; docs: `docs/fatx.md`.
- Reader: 4 KiB `FATX` superblock, sector size 512/4096 auto-detected, FAT16/FAT32 layout (`fatEntries`, `fatSize` rounded to 4 KiB, `clusterOffset`, `maxCluster`), FAT media marker/end/data entries, contiguous cluster chains for files and directories, 64-byte directory entries (0xE5 deleted, 0xFF/0x00 end markers, volume entries skipped), UTF-8 names up to 42 bytes with Latin-1 fallback, read-only/directory attributes, FATX timestamps (epoch 2000, 2-second resolution), root directory identity `fatx:<rootCluster>`.
- Writer: fresh FATX volume (superblock filled 0xFF + fields, FAT[0] media marker, FAT16/FAT32 automatic, contiguous cluster chains, directory clusters filled 0xFF and entries sorted by name, empty files first cluster 0); options `fatx.sector` (512/4096), `fatx.cluster` (sector * power-of-two sectors, default 4096, max 4 MiB), `fatx.sectors` (0 = from FsSize or auto-fit); names UTF-8 <=42 bytes, rejects controls and `/ \\ : * ? " < > |`, duplicates, symlinks/devices/FIFO/socket, depth >64, too-small volumes; read-only attribute when no write bits are set, modes normalised to 0755/0644 (0555/0444 read-only), owners 0/0.
- Fixture: `fatx-sample.img.gz` (independently built by `tools/checkers/fatx/fatx_tool.py`: 1 MiB, 512-byte sectors, 4096-byte clusters, FAT16, nested `SUB`, read-only file and 300000-byte file); checker validates fixture and C# writer outputs; `libfatx`/`pyfatx` opened fixture and writer images (512/4096 sectors, FAT16 and 35.8 MB FAT32) and read all files byte-for-byte.

## Acorn ADFS new-map (FileCore E+)

- `fs.adfs-newmap` (aliases `adfs-newmap`, `adfs-new`, `adfs-eplus`, `adfs-e`, `filecore-newmap`, `filecore-eplus`, `riscos4`, `eplus`), read/write, in `AcornAdfsNewMapFormat.cs`, `AcornAdfsNewMapStructures.cs`, `AcornAdfsNewMapReader.cs`, `AcornAdfsNewMapWriter.cs`, `AcornAdfsNewMapFilesystemPlugin.cs`; docs: `docs/adfs-newmap.md`.
- Reader: boot block at `0xC00` with carry checksum, 60-byte disc record (sector sizes 512..4096, `bpmb`, `nzones`, `zone_spare`, `idlen`, root indirect address/size, big flag/version), zoned map at `nzones/2` with two copies, zone check bytes + cross-check XOR, fragment parsing/free chains, indirect disc addresses with shared-object sector offsets, `SBPr`/`oven` big directories with version/check byte/name heap/parent checks, long Latin-1 names <=255, load/exec/access xattrs and POSIX mode mapping; directories cycled/depth guarded; `IsComplete=false` on unreadable file objects.
- Writer: fresh big-directory new-map volume; layout search (`bpmb`/zones/spare/idlen) satisfying map copies inside disc, zone fragment/LFAU constraints, last-zone overhang and zone-0 boot area; fixed object 2 map/zone-0 areas, root object in map zone, object 1 overhang, unique object ids/slots and one-or-more fragments per object incl. multi-fragment 2 MB file, directories sorted and serialized after addresses assigned; options `adfs-newmap.name` (1..10 ASCII), `adfs-newmap.sector` (512/1024/2048/4096), `adfs-newmap.sectors` (0=FsSize/auto); symlinks written as target-text files, devices/FIFO/socket rejected; invalid names (control/DEL/`/`/`.`/`..`/>255 bytes), duplicates, deep trees, invalid options and too-small volumes rejected.
- Fixture: `adfs-newmap-sample.img.gz` (12 MiB, independently built by `tools/checkers/acorn-adfs/adfs_newmap_tool.py`: root long file, 300000-byte file, empty/readonly files, `SUB/DEEP`, 60-entry long directory); checker validates fixture and C# writer outputs; `c-jo/adfs-tools` `Map.validate`/`BigDir`/walk validated fixture and writer images (512-byte sector 12 MiB, 4096-byte sector 4 MiB, multi-fragment 2 MB file) with exact hashes.

## Symbian OS / EPOC ROFS

- `fs.rofs` (format `rofs`, aliases `rofs2`, `symbian-rofs`, `symbian`, `symbian-os`, `epoc`, `epoc-rofs`; extension `rofs`), read/write, in `RofsFormat.cs`, `RofsReader.cs`, `RofsWriter.cs`, `RofsFilesystemPlugin.cs`; docs: `docs/rofs.md`.
- Reader: 48-byte header (`ROFS` format 0x200, or legacy `ROFL` below 0x200), Symbian TTime timestamp (microseconds since 0000-01-01 with pre-1600 Julian leaps), directory blocks with `TRofsDir` header (12 bytes) and sorted 16-bit word-offset tables (Symbian ASCII-case-folded comparison), 30-byte modern entries with 16-byte cached first-content header, UTF-16LE names, 4-byte aligned contents, empty/hidden files, modes 0444/0644 files and 0755/0555 directories, `IsComplete`, root info and `rofs:<offset>` directory identities; corrupt sort/entry/address marks incomplete, bad header/root throws. `ROFx` core-reference extensions are rejected.
- Writer: fresh modern `ROFS` image in memory (`RawStream`/inherited `WriteFsTo`); options `rofs.maxsize` (default 4194304, `rofssize`; image must fit), `rofs.version` (`major.minor[.build]`), `rofs.time` (ISO-8601 UTC, empty=now); reproduces ROFSBUILD layout (unpadded last entry, sort-table counts/word offsets, 0xFF padding, first-16-byte header cache); files/dirs/empty files/hardlinked-file duplication; rejects xattrs (incl. root), symlinks/devices/FIFO/socket, invalid/duplicate names (ASCII-case-folded), depth >64, >65535 entries, directory blocks >65535, invalid options, overflow and images >2 GiB.
- Fixtures: `rofs-build202.rofs.gz` (original Symbian `ROFSBUILD` 2.02 Build 596: 5 dirs, 8 files incl. empty + 3000-byte file), `rofs-independent.rofs.gz` and `rofs-independent-legacy.rofs.gz` (Python `rofs_tool.py gen`: 7 dirs, 27 files, UTF-16/Cyrillic names, empty/3000-byte files, nested/empty dirs, modern ROFS and legacy ROFL). Checker `tools/checkers/rofs/rofs_tool.py` (`list`, `check`, `extract`, `gen [--legacy]`) reports OK for official, independent and C# writer outputs; also checked ROFSBUILD 2.01/2.02 mini fixtures. Format cross-checked with Symbian `rofs.h`/`sr_rofs.cpp`, EKA2L1 `rofs.cpp` and NokiaCooker `Rofs.cs`; no Symbian device/kernel mount oracle. `RofsTests.cs` 9 tests. FFS/LFFS raw flash filesystems are not implemented (no public on-disk spec/fixtures/oracle).
## SCO UnixWare / OpenServer BFS

- `fs.sco-bfs` (format `sco-bfs`, aliases `sco-bfs`, `sco`, `sco-unixware-bfs`, `unixware-bfs`, `openserver-bfs`; extension `bfs`), read/write, in `ScoBfsFormat.cs`, `ScoBfsReader.cs`, `ScoBfsWriter.cs`, `ScoBfsFilesystemPlugin.cs`; docs: `docs/sco-bfs.md`. Unrelated to BeOS BFS (`fs.bfs`).
- Layout: 512-byte blocks; block 0 superblock (magic `0x1BADFACE`, `s_start` byte offset = 512 + inodes*64 (unaligned for inode counts not divisible by 8), `s_end` = blocks*512-1, `s_from/to/backup_from/to` = -1 clean, 6-byte `fsname`/`volume`); inodes 64 bytes from byte 512 (8/block, ino 2 root, count 1..512, `i_sblock/i_eblock/i_eoffset/i_vtype/i_mode+type/uid/gid/nlink/atime/mtime/ctime`); flat root only with 16-byte entries (u16 ino + 14-byte name, `.`/`..` to ino 2), root directory reserves `ceil(inodes/32)` blocks, file data contiguous after it, empty files `sblock=eblock=0, eoffset=0xFFFFFFFF`, hardlinks share inode/nlink; no subdirectories/symlinks/devices/FIFO/socket/xattrs.
- Reader: validates geometry/inode table (including `-N 50` unaligned start), root inode/block range/dir size multiple 16, entries/names/inode fields/`i_ino`/contiguous block count/root reservation overlap and nlink ref counts; root uid/gid/mode via `IRootFsInfo`, identity `sco-bfs:root`; Mod from `i_mtime`; unclean flags/damage set `IsComplete=false` or throw for bad header/root; hardlink `InodeId`/`LinkCount`.
- Writer: in-memory `RawStream`/inherited `WriteFsTo`; options `sco-bfs.blocks` (0=FsSize/512 or auto-fit with mkfs minimum 32 data blocks), `sco-bfs.inodes` (0=mkfs formula `8*(blocks/800)` clamped 48..512, auto-raised to fit files/root; explicit 1..512), `sco-bfs.fsname`/`volume` (1..6 bytes, default six spaces, zero-padded like mkfs); flat root regular files only, UTF-8 names 1..14 bytes, hardlinks (`HardlinkId` shared inode/content/nlink), modes/uid/gid/u32 Unix seconds; rejects dirs/symlinks/devices/FIFO/socket/xattrs, invalid/duplicate/long names, bad options/labels/oversize/volume-full/inode/root-entry limits.
- Fixtures: `sco-bfs-mkfs-1m.img.gz` (real `mkfs.bfs -V MYVOL -F MYFS`, 1 MiB, 48 inodes), `sco-bfs-mkfs-n50.img.gz` (real `mkfs.bfs -N 50`, 1 MiB), `sco-bfs-independent.img.gz` (Python `sco_bfs_tool.py gen`, 2 MiB, 96 inodes, 11 entries/10 inodes: hardlink pair, empty, 3000B/600B, 14-byte + UTF-8 names, modes 0444/04755, uid/gid/times).
- Validation: C# writer reproduces both real mkfs empty images byte-for-byte (including timestamps and unaligned `s_start`); Python checker `tools/checkers/sco-bfs/sco_bfs_tool.py` (`list`, `check`, `extract`, `gen`) reports `RESULT: OK` on all fixtures and C# writer full-tree output; structures cross-checked against Linux `fs/bfs` v6.6 and util-linux `mkfs.bfs.c`; WSL kernel `CONFIG_BFS_FS` is not set (no mount oracle). `ScoBfsTests.cs` 8 tests.

## VMware VMFS6

- `fs.vmfs6` (format `vmfs6`, aliases `vmfs6`, `vmware-vmfs6`, `vmfs-6`, `esxi-vmfs6`; extension `vmfs6`), **read-only**, in `Vmfs6Format.cs`, `Vmfs6Reader.cs`, `Vmfs6FilesystemPlugin.cs`; docs: `docs/vmfs6.md`.
- Reader: GPT (512/4096 sectors, verified header/table CRC, one VMFS partition) or bare partition window; LVM6 device header/volume descriptor/physical extent runs (single volume, single device); VMFS 6.82 (24.82) filesystem descriptor with verified geometry/UUID match; store-backed (`IRandomAccessStore`) so large/partial images open without materialization; `.fdc/.sbc/.pbc/.pb2` resource files opened in dependency rounds; `.fbb.sf` large/nested small header check; SFB/SB/LFB and PB/PB2 pointer block maps (direct, indirect, double indirect, resident), holes and to-be-zeroed zeros, sparse clipping, multi-block directories, UTF-8 names, symlinks, hardlink identities, root uid/gid/mode, heartbeat count; rejects VMFS-L/VMFS5, unsupported geometry/alignment/versions, multi-device/chained LVM, nested resources, COW blocks, `.pbc.sf` pointer blocks, `..` paths; corrupt structure/locked (mode 1/3) files mark `IsComplete=false`.
- Fixtures: `fixture-pb2-v1.parts.gz/.ranges` (real openvmfs ESXi 7.0.3 256 GiB datastore partial image, 25 ranges/38 MiB raw: `.sbc.sf` second pointer block in `.pb2.sf`, `pb2/r000/r447`, 400 MiB indirect file, dir counts 449/600/508, eight verifiable files) and `synthetic-fixture.parts.gz/.ranges` (independent Python generator: 1 GiB GPT VMFS6 volume covering resident/file blocks/sub-blocks/holes/to-be-zeroed/indirect/double-indirect/PB2/LFB/multi-block dirs/symlinks/hardlinks/metadata).
- Checker/generator: `tools/checkers/vmfs6/vmfs6_tool.py` (`gen <prefix>`, `check <prefix> [--allow-partial] [--list]`); strict check walks the synthetic tree (4 dirs, 33 file names/32 unique inodes, symlink, hardlink) with per-file SHA-256 and `RESULT: OK`; `--allow-partial` validates the real openvmfs partial headers/resources and root listing; regenerated synthetic fixture is byte-identical. No ESXi/vmfs mount oracle available; tests `Vmfs6Tests.cs` 7 tests.