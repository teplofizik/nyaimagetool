# OS-9 RBF (`fs.os9`, read/write)

RBF is the random-block file manager used by 6809 OS-9 (CoCo OS-9 Level 1 and
Level 2), OS-9/68k and OS-9000.

- Plugin: `fs.os9` (aliases `rbf`, `os9rbf`, `os-9`, `coco-os9`, `os9-68k`,
  `os-9000`, `os9k`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/Os9Rbf{Reader,Writer,FilesystemPlugin}.cs`.
- Extensions: `os9` (detection is content-based, so `.dsk` images work too).
- The writer emits the classic 6809 layout (256- or 512-byte sectors); the
  reader additionally reads OS-9/68k, OS-9000, half-sector, boot-sector and
  MBR-partitioned disks.

## Layout (OS-9/6809 and OS-9/68k)

- LSN0: `DD.TOT` (3 bytes), `DD.TKS` (sectors/track), `DD.MAP` (bitmap bytes),
  `DD.BIT` (sectors per bitmap bit), `DD.DIR` (root file-descriptor LSN),
  owner/attributes, disk ID/format, creation date and the 32-byte disk name.
  OS-9/68k adds `DD.SYNC` (`Cruz` @0x60), `DD.MAPLSN` (@0x64),
  `DD.LSNSIZE` (@0x68, 256..4096) and `DD.VERSID` (@0x6A).
- LSN1: allocation bitmap (`DD.MAP` bytes).
- A **directory entry** is 32 bytes: an OS-9/6809 name of up to 29 bytes or
  an OS-9/68k name of up to 28 bytes (the last character has the high bit set)
  followed by the 3-byte big-endian FD LSN (the 68k 4-byte field has a zero
  high byte at +28; the reader accepts both encodings).
- A **file descriptor** is one sector: `FD.ATT`, owner group/user, modification
  date, link count, 4-byte size, creation date and segment entries
  (`3-byte LSN + 2-byte sector count`). Segment capacity follows the sector
  size: 48 for 256 bytes, 99 for 512, 201 for 1024, 406 for 2048, 816 for
  4096. Data is read from the segments in order and truncated to `FD.SIZ`.
- Attribute bits: `0x80` directory, `0x01/0x02/0x04` owner read/write/execute,
  `0x08/0x10/0x20` public read/write/execute. Directories become mode `0755`;
  files with no write bits become `0444`, otherwise `0644`.
- Sector sizes 256..4096 are detected from `DD.LSNSIZE` when present; older
  disks try 256, the CoCo half-sector layout, then 512/1024/2048/4096 using
  the root FD and `..`/`.` directory entries as structural validation.
- CoCo hard-disk **half-sector** images store each 256-byte sector in the
  first half of a 512-byte block; the reader maps them transparently and
  reports `SectorSize = 256`, `HalfSectors = true`.

## OS-9000, PC boot sector and MBR

`Os9RbfReader` also detects and reads:

- **OS-9000 RBF**, big- or little-endian: ID block magic `AD B0 B0 AD`
  at block 0 (or after a 512-byte PC boot sector), block size 256..4096,
  total blocks @8, bitmap FD @28, root FD @40, volume name @56 (31 chars),
  byte order flag @88 (`B`/`L`, with block-size heuristic fallback).
- **OS-9000 file descriptors** (`FD B0 B0 FD`): header 48 bytes (flags,
  group/user, links, size, creation/modification time), 8-byte segments
  (`u32 start, u32 count`) in block order, FD ring links in the last 8 bytes
  (previous, next), and inline `FDF_SMALL` files in the FD block after the
  header. Directories are 64-byte entries with a NUL-terminated name of up
  to 43 bytes and a 32-bit FD block at +60; `.` and `..` are skipped.
  Permission flags map owner/group/world bits to Unix mode, and `FDF_SYMLINK`
  entries are exposed as symlinks.
- **PC boot sector**: an OS-9000 volume starting 512 bytes into an image or
  MBR partition is recognised (`BaseOffset`, `HasBootSector`).
- **MBR partition table**: primary partitions are scanned when the whole
  image is not itself a volume; the first OS-9/68k/OS-9000 volume wins and
  reports `MbrIndex`. MBR entries of type `0x76` (Amiga RDB) or images with
  an RDSK block in their first 16 sectors are left to the RDB plugin.
- **Amiga RDB**: a raw `.hdf` passed directly to `Os9RbfReader` is scanned for
  an OS-9 partition; the `image.amiga-rdb` plugin can also expose partitions
  individually.

## Notes

- directories contain `.` and `..` entries; they are skipped, and directory
  recursion is protected against loops;
- hard-linked files (the same FD LSN from several entries) are exposed as
  separate files with the same content;
- OS-9 does not store Unix-style group/other permissions; the owner/public bits
  are mapped as described above (OS-9000 uses its own 9 permission bits).

## Writer

`Os9RbfWriter` builds a fresh image:

- `set ramfs os9.tracks 35|40|80` — tracks (default 35);
- `set ramfs os9.spt 18` — sectors per track (default 18);
- `set ramfs os9.sector-size 256|512` — sector size (default 256);
- `set ramfs os9.name "DISK NAME"` — 32-character disk name (default `NYAFS`);
- `set ramfs os9.sas 8` — directory sector allocation size (default 8, the
  ToolShed/OS-9 default);
- `set ramfs os9.fmt 2` — `DD.FMT` byte (default 2 = 48 tpi, double density,
  single sided).

When the loaded filesystem size matches 35/40/80 tracks x 18 sectors x 256/512
bytes, the geometry is taken from the size; otherwise the options are used.
The writer emits:

- LSN0 with total sectors, `DD.MAP`, 1-sector clusters, root FD LSN, the 6809
  default path descriptor and the disk name;
- the allocation bitmap at LSN1, MSB-first, **set bit = allocated**; padding
  and non-existent clusters are marked allocated;
- the root FD right after the bitmap and the root directory data immediately
  after it;
- `.`/`..` plus one 32-byte entry per child in every directory; names are
  high-bit terminated;
- FDs with attributes `0xBF` for directories, `0x3F` for writable files and
  `0x2D` for read-only files (no write bits in the mode), UTC dates, exact
  sizes and up to 48 segments;
- directory data preallocated in `os9.sas`-sized multiples, files allocated
  with exact sector counts; zero-length files have no segments.

Images are checked with ToolShed: `os9 dcheck` reports an intact file structure,
`os9 dir -e`/`os9 copy` read the contents, and `os9 copy`/`os9 makdir` can add
files and subdirectories to the written image (including inside a subdirectory).

## Verification

- fixture `NyaFsTests/Fixtures/os9/os9-test.os9` (ToolShed `os9 format` +
  `os9 copy`, 35T/18S/256B): text `HELLO`, `DATA/BIN` (3000 bytes), read-only
  `RO`;
- real Tandy OS-9 Level 1 v02.01.00 system disk
  (`public/ancient/os9-l1v201b.dsk`): 85 modules + 5 definition files, matching
  `os9 dir -e`; `MODULES/ioman`, `MODULES/sysgo`, `MODULES/rbf.mn` and
  `DEFS/OS9Defs` match `os9 copy` byte-for-byte (SHA-256 for `ioman` is pinned
  in the test);
- a 360K OS-9 Level 2 development disk (80 tracks) also reads correctly;
- written 35/40/80-track and 512-byte-sector images pass `os9 dcheck`; a
  123-file tree (120 root files, empty file, three nested directories) reads
  back through the writer/reader and is accepted by ToolShed;
- `os9 copy` extracts `HELLO`, `DATA/BIN` and `RO` byte-for-byte from a written
  image, and `os9 copy`/`os9 makdir` can extend it without breaking the bitmap;
- `Os9RbfTests` covers the fixture, the real disk, writer round-trips, all
  geometries, deep directory nesting and the plugin/pipeline path; OS-9
  variants are covered by `os9-68k-512.img.gz` (OS-9/68k, 512-byte sectors),
  `os9k-le-512.img.gz` (OS-9000 little-endian, 512-byte blocks) and
  `os9k-be-1024.img.gz` (OS-9000 big-endian, 1024-byte blocks) generated with
  the [os9-rbf-handler](https://github.com/cdhooper/amiga_os9_rbf_handler)
  host `rbftool`/`rbfcheck` (all three report `no errors`), plus synthetic
  tests for half-sector layout, PC boot sector, MBR partitions (including the
  Amiga RDB type `0x76` exclusion) and malformed/truncated images.

References: ToolShed (`librbf`, `include/os9path.h`),
<https://github.com/nitros9project/toolshed>, OS-9 RBF documentation,
AmiFUSE `amifuse/rbf_image.py` and `os9-rbf-handler` (`core9/`, `core9k/`,
`test_rbf_image.py`).
