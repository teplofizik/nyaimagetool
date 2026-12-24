# QNX ETFS (`fs.qnxetfs`, read/write)

QNX ETFS (Embedded Transaction File System) is a page/erase-block
transaction filesystem for raw flash. Every flash page stores data bytes
followed by a 16-byte transaction record (usually in NAND OOB/spare); the
live filesystem is reconstructed by replaying transactions, and file
metadata lives in a special `.filetable` file.

- Plugin: `fs.qnxetfs` (aliases `qnx-etfs`, `qnxetfs`, `etfs`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/QnxEtfsReader.cs`, `QnxEtfsWriter.cs`,
  `QnxEtfsFilesystemPlugin.cs`.
- Extension: `etfs`. There is no magic; detection tries page sizes
  512/1024/2048/4096/8192/16384 (unit = page + 16) and requires the
  `.filetable` at fid 1 to contain a directory root at fid 0 and at least
  three fixed reserved names.

## Flash pages

- Page unit: `page_size` data bytes + 16-byte transaction record:
  `fid` u32 LE @0, `cluster` u32 LE @4, `nclusters` u16 LE @8,
  `tacode` u8 @10, `dacode` u8 @11, `sequence` u32 LE @12.
- Only pages with `(tacode & 0x0F)` equal to `0` (ok) or `1` (ecc) and
  `fid != 0xFFFFFFFF` are active.
- For each `(fid, cluster)` the page with the highest `sequence` wins;
  equal sequence uses the later physical page (matching qnxmount/qnxprobe).
- Missing clusters in a file read as `0xFF` bytes (flash-erased), subject
  to the file size from `.filetable`.

## `.filetable` and fids

- Fixed ids: `0` root (directory, empty name), `1` `.filetable`,
  `2` `.badblks`, `3` `.counts`, `4` `.lost+found` (directory), `5`
  `.reserved`; user objects start at fid 6.
- `.filetable` is itself a file (fid 1): its data clusters contain 64-byte
  entries indexed by fid. A page holds `page_size / 64` entries; missing
  filetable clusters read as zeros/invalid slots.
- Entry layout (64 bytes, LE):
  - `efid` u16 @0, `pfid` u16 @2;
  - regular entry (`efid != 0xFFFF`, `efid != 0x8000`, `pfid != 0xFFFF`):
    mode u32 @4, uid @8, gid @12, atime @16, mtime @20, ctime @24, size
    @28, short name[32] @32;
  - extension name entry (`efid == 0x8000`): continuation name[59] @4..62,
    type byte @63 (must be 0); it belongs to main fid stored in `pfid`.
  - `efid == 0xFFFF` is unused/invalid; `pfid == 0xFFFF` marks deleted or
    unparented entries.
- Full name = short name (first 32 bytes) plus extension name (up to 59
  bytes), so names can reach 91 bytes. Parent is `pfid`; entries whose
  parent is missing/broken or in a cycle are attached under a synthetic
  `/recovered_files` directory.
- Modes are POSIX: directories, regular files, symlinks (target is file
  data), FIFO, sockets, char/block devices. Directories have `size == 0`.
- Reserved fids 1..5 are hidden from the file tree; root uid/gid/mode are
  reported through `IRootFsInfo`.
- Optional deleted-file recovery: `new QnxEtfsReader(Data, SourceName,
  RecoverDeleted: true)` (or `new QnxEtfsReader(Data, null, true)`). The live
  tree is unchanged otherwise; without the flag no `/lost+found` is created.
  Properties: `RecoverDeleted`, `RecoveryIncomplete`,
  `RecoveredFileCount`. All active transaction pages are replayed in
  `(sequence, physical page)` order while keeping page history; every
  historical `.filetable` snapshot is rebuilt, and a regular-file slot
  (`fid >= 6`) that disappears (or is marked `pfid == 0xFFFF`) is reported as
  deleted. Its parent path comes from the previous snapshot, and its content
  is reconstructed from the latest historical page of each `(fid, cluster)`
  as of the deletion point. Renames that keep the same fid are not treated as
  deletions. Layout:
  - `/lost+found/deleted/<parent-path>/<name>` — complete recovered file;
  - `/lost+found/incomplete/<parent-path>/<name>` — a required cluster page
    was absent/reused before deletion; missing bytes are `0xFF` and
    `RecoveryIncomplete = true`.
  Names containing `/` or NUL become `_`; collisions get `~2`, `~3`, ...
  suffixes. Only regular files are recovered.

## Writer

Options (`set ramfs etfs.<name> <value>`):

- `etfs.page-size` — `512`, `1024` (default), `2048`, `4096`, `8192` or
  `16384` bytes of data per page; transaction record adds 16 bytes.
- `etfs.pages` — total page count when `FsSize` is not set (default 256).

If `FsSize` is set it must be a multiple of `page_size + 16` and takes
precedence (`pages = FsSize / (page_size + 16)`). The writer produces a
fresh linear transaction image:

- page data followed by transaction `fid, cluster, nclusters=1, tacode=0,
  dacode=0, sequence=1`; unused pages are erased `0xFF` including the
  transaction record;
- filetable entries for fids 0..5 (root, `.filetable`, `.badblks` = ALLOC
  page filled `0xFF`, `.counts` = zero page with size 40, `.lost+found`,
  `.reserved`) and user objects starting at fid 6; long names >32 bytes
  allocate an extension entry fid; unused filetable slots are `0xFFFF`;
- `.filetable` size is `ceil(total_fids * 64 / page_size) * page_size`;
- files/symlinks are stored one page per cluster, last page zero padded,
  truncated to size on read; empty files have no data pages; directories,
  FIFOs and other non-file types have no data pages;
- root and reserved entries take root timestamps/ownership; user entries
  store uid/gid/mode/mtime (atime/ctime copied from mtime);
- duplicate names, names containing `/`, `\0` (or `\`), names over 91 bytes
  and insufficient page count are rejected.

Limitations: no garbage collection/wear levelling, no deleted transaction
history generation by the writer, no multi-page contiguous transaction
(`nclusters` fixed to 1), no big-endian ETFS output (all known ETFS images
are little-endian), no bad-block handling (`.badblks` is informational), no
original page-size auto-preservation across `load`/`store` (use
`etfs.page-size` when needed). Recovery is read-only, works on regular files
only, and reconstructs historical filetable snapshots in `(sequence, page)`
order; it does not verify deleted entries against later cluster reuse beyond
marking missing pages incomplete.

## Verification

- Real QNX ETFS fixture `NyaFsTests/Fixtures/qnxetfs/etfs-test_image.bin.gz`
  (960 pages of 1024+16 bytes, ~975 KiB) and reference tar
  `etfs-test_image.tar.gz` generated on QNX: all 32 tar entries match in
  names, types, modes, uid/gid, mtime, symlink targets and file contents;
  reserved fids are hidden; transaction replay picks the highest-sequence
  pages (sequence 1/2, overwritten clusters, earlier/later page ties).
- Transaction replay fixture `etfs-transactions.bin.gz` (synthetic
  45-page image with multiple cluster sequences and `nclusters` values):
  reader reconstructs the same entries and reads the 16 KiB file.
- `NyaFsTests/QnxFlashFsTests.cs` covers ETFS real image + tar, plugin
  import, transaction replay image, and writer round-trips at page sizes
  512/1024/2048 with nested directories, a >32-byte extension name, empty
  file/dir, FIFO, symlink, 3 KB file, plus invalid input rejection.
- Independent `qnxmount` ETFS parser (Kaitai spec from QNX `etfs.h`,
  run in WSL) reads our 1024-byte and 512-byte writer images: all visible
  files, nested paths, extension long name, symlink target, modes and
  contents match.
- `NyaFsTests/QnxRecoveryTests.cs`: real `etfs-test_image.bin.gz` with
  recovery enabled finds `lost+found/deleted/this_file_is_removed` (16 bytes
  from historical page 353 before the fid 8 slot was reused at page 360);
  a modified copy with page 353's transaction record erased yields
  `lost+found/incomplete/this_file_is_removed` (16 bytes of `0xFF`,
  `RecoveryIncomplete = true`) while the live tree still has its 12 entries;
  default readers have no `/lost+found`.
- CLI `load ... ls / ... store ... ramfs qnxetfs` round-trip works.

References: `NetherlandsForensicInstitute/qnxmount` ETFS spec/interface,
`abrignoni/qnxprobe` ETFS walker, QNX `fs/etfs.h`.
