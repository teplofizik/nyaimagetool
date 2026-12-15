# OS-9 RBF (`fs.os9`, read/write)

RBF is the random-block file manager used by 6809 OS-9 (CoCo OS-9 Level 1 and
Level 2) and compatible systems.

- Plugin: `fs.os9` (aliases `rbf`, `os9rbf`, `os-9`, `coco-os9`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/Os9Rbf{Reader,Writer,FilesystemPlugin}.cs`.
- Extensions: `os9` (detection is content-based, so `.dsk` images work too).

## Layout

- LSN0: `DD.TOT` (3 bytes), `DD.TKS` (sectors/track), `DD.MAP` (bitmap bytes),
  `DD.BIT` (sectors per bitmap bit), `DD.DIR` (root file-descriptor LSN),
  owner/attributes, disk ID/format, creation date and the 32-byte disk name.
- LSN1: allocation bitmap (`DD.MAP` bytes).
- A **directory entry** is 32 bytes: a 29-byte name (the last character has the
  high bit set) followed by a 3-byte LSN of the file descriptor.
- A **file descriptor** is one sector: `FD.ATT`, owner/group, modification date,
  link count, 4-byte size, creation date and 48 five-byte segments
  (`3-byte LSN + 2-byte sector count`). Data is read from the segments in order
  and truncated to `FD.SIZ`.
- Attribute bits: `0x80` directory, `0x01/0x02/0x04` owner read/write/execute,
  `0x08/0x10/0x20` public read/write/execute. Directories become mode `0755`;
  files with no write bits become `0444`, otherwise `0644`.
- The sector size is derived from `image length / DD.TOT` (256 or 512 bytes), so
  35/40/80-track Level 1/2 images work without a separate geometry table.

## Notes

- directories contain `.` and `..` entries; they are skipped, and directory
  recursion is protected against loops;
- hard-linked files (the same FD LSN from several entries) are exposed as
  separate files with the same content;
- OS-9 does not store Unix-style group/other permissions; the owner/public bits
  are mapped as described above.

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
  geometries, deep directory nesting and the plugin/pipeline path.

References: ToolShed (`librbf`, `include/os9path.h`),
<https://github.com/nitros9project/toolshed>, OS-9 RBF documentation.
