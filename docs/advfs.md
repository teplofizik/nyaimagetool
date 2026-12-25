# AdvFS (Tru64 / Digital UNIX Advanced File System) — read/write

`NyaFsAncientFs` reads AdvFS disk images (ODS v3 / v4), including filesets,
clone snapshots (one-level copy-on-write fallback), sparse extents, fragment
tails, inline symlinks, nested directories and multi-volume striped domains.
It also writes fresh ODS v3 / v4 single-volume images from the universal
filesystem tree, with sparse extents and frag-file tails.

- Plugin: `fs.advfs` (aliases `advfs`, `tru64`, `tru64-advfs`,
  `digital-unix-advfs`, `osf-advfs`), **read/write**.
- Files: `Plugins/NyaFsAncientFs/AdvfsReader.cs`,
  `AdvfsWriter.cs`, `AdvfsFilesystemPlugin.cs`.

## On-disk format notes

All fields are little-endian, pages are 8192 bytes, disk blocks 512 bytes.

- **Detection**: magic `0x11081953` at absolute byte offset
  `16*512 + 1372 = 9564` (fake superblock page at block 16, magic at page
  offset 1372). ODS version is detected from the page header at volume page 2
  (`pg_id_ver` at page offset 12, bits `31..27`): `3` = Digital UNIX / Tru64
  v4.x, `4` = Tru64 v5.x.
- **BMT/RBMT**: page 2 is BMT page 0 on ODS v3, or RBMT page 0 on ODS v4.
  Reserved cells: v3 `0` BMT, `1` SBM, `2` BFSDIR, `3` FTX log, `4` extension,
  `5` misc; v4 adds `4` BMT proper, `5` misc, `6` RBMT extension. Each page
  holds 28 mcells (292 bytes: next mcell id/page, next vd, tag + fileset tag,
  268 bytes of 4-byte-aligned typed records with `bCnt/type/version` header;
  `bCnt` includes the header). BMT/RBMT extent maps are bootstrapped from
  their reserved `BSR_XTNTS` records.
- **Domain/filesets**: domain attributes are found on the page-2 metadata page
  (`BSR_DMN_ATTR`, mutable attributes `BSR_DMN_MATTR`, volume attributes
  `BSR_VD_ATTR`). Filesets are enumerated from the BFSDIR tag directory
  (`BSR_BFS_ATTR` records in mcells); the first non-clone fileset is selected
  by default, or a named fileset can be selected by the API constructor.
- **Extents**: boundary list of `(bs_page, vd_blk)` descriptors, mapped in
  8192-byte pages; `0xFFFFFFFF` = sparse/end boundary, `0xFFFFFFFE` = clone
  permanent hole, and `vd_blk == 0` is treated as a V3 clone stub. ODS v3
  non-reserved files keep real descriptors in chained `BSR_SHADOW_XTNTS`
  mcells (primary stubs are discarded), ODS v4 uses overflow
  `BSR_XTRA_XTNTS`. Multi-map chains are followed with loop limits.
- **File data**: inline `BMTR_FS_DATA` record for fast symlinks/small inline
  files; full pages from extents; sub-page tails (or whole files `< 8 KiB`)
  from the fileset fragment file (fixed tag 1) addressed in 1 KiB slots via
  `frag_slot`, `frag_type`, `frag_page_offset`; holes and missing pages read
  as zeroes. A clone fileset's permanent-hole pages fall back to the same file
  tag in the original fileset (one level of fallback).
- **Directories**: directory data is a regular bitfile; each 8192-byte page
  has sixteen 512-byte entry blocks. Entries are variable length
  (`tag_num u32`, `entry_size u16`, `name_count u16`, name bytes, 4-byte
  padding, trailing 8-byte `bf_tag`); entries never cross a 512-byte block.
  Deleted entries (`tag_num == 0`) are skipped.
- **Metadata**: `BMTR_FS_STAT` (88 bytes) supplies tag/ino, POSIX mode, uid,
  gid, 64-bit size, atime/mtime/ctime with microseconds, parent dir tag, frag
  fields and link count. Root directory tag is `2`.
- **Reader API**: `AdvfsReader` exposes `OdsVersion`, `VolumeName` /
  `FilesetName`, `FilesetNames`, `DomainIdSec/Usec`, `DeclaredVolumeCount`,
  `SelectedFilesetIsClone`, `VolumeCount`, `VolumeBytes`, `TotalVolumeBytes`,
  `IsComplete`, `IsAdvfs`, `HasInlineData(path)`,
  `TryGetFragInfo(path, out slot, out type, out pageOffset)`,
  plus the standard `IFilesystemReader` (`Read`, `ReadDir`, `ReadLink`,
  `ReadDevice`), `IRootFsInfo`, `IDirectoryIdentity` and `IReadCompleteness`.
  Constructors: `new AdvfsReader(data, sourceName, filesetName)` and
  `new AdvfsReader(IReadOnlyList<byte[]> volumes, sourceName, filesetName)`
  for multi-volume/striped domains (up to 8 volumes; secondary volumes are
  attached by `VD_ATTR.vd_index` after validating magic/version/domain id and
  building each volume's own BMT map). The single `byte[]` constructor also
  auto-splits concatenated member volumes (each volume's `VD_ATTR.vd_blk_cnt`
  gives its byte length; the next member must start with AdvFS magic), so
  `cat vol1 vol2 > domain.bin` loads through the normal plugin entry point.
  Multi-volume extent chains cross volumes via `next_vd_index`, and striped
  bitfiles (`BSXMT_STRIPE`) are interleaved from their shadow-column records
  using `segment_size` pages. `ReadDir` reports sparse extents as
  `FileRanges` (`Hole`, including `TERM`/`PERM_HOLE` logical ranges; the
  trailing terminator is not a hole). `ReadDevice` decodes the 32-bit
  `BMTR_FS_STAT` rdev at offset 12 as `(major<<8)|minor` (major ≤ 24 bits,
  minor ≤ 8 bits).

## Writer

`AdvfsWriter` builds fresh single-volume **ODS v3** (Digital UNIX 4.x) or
**ODS v4** (Tru64 UNIX 5.x) images compatible with real AdvFS readers
(`advfs-fuse`'s `advfs-tool` and the reader in this plugin).
`store out.vdisk ramfs advfs` uses it through the plugin.

Options (`set ramfs advfs.<name> <value>`):

- `advfs.name` — fileset name, 1..31 printable ASCII characters without `/`
  (default `default`), visible as `FilesetName`/`VolumeName`;
- `advfs.size` — volume size in bytes or with `K`/`M`/`G` suffix (default
  `auto`: use `FsSize` if set, otherwise choose at least 16 MiB; explicit
  range 256..262144 pages, i.e. 2 MiB..2 GiB, must be a multiple of 8192);
- `advfs.version` — `4` (default, Tru64 5.x RBMT layout) or `3`
  (Digital UNIX 4.x: no RBMT, page 2 is BMT page 0, reserved cells 0..5);
- `advfs.frag-tails` — `true` (default) stores sub-page file/symlink tails of
  1..7 KiB in the fileset frag file (tag 1, 1 KiB slots, `frag_type` 1..7,
  `frag_page_offset`); `false` stores tails zero-padded in extents;
- `advfs.inline-data` — `true` (default) stores non-empty regular files and
  symlinks up to 256 bytes (without sparse ranges) inline in `BMTR_FS_DATA`
  records. Up to 88 bytes fit in the primary mcell; 89..256 bytes use one
  chained metadata mcell (`next_mcid`, same tag); larger content uses
  sparse/dense extents and optional frag tails. `false` disables inline data;
- `advfs.sparse-files` — `auto` (default: keep `FileRanges`
  `Hole`/`Unwritten` as sparse extents), `true` (generate holes for all-zero
  pages when no ranges exist), `false` (dense). AdvFS has no unwritten flag,
  so both `Hole` and `Unwritten` are emitted as sparse-hole extents.

Layout emitted: legacy fake superblock magic at `page 1 + 1372`; for v4 RBMT
page 0 at page 2 (cells 0 RBMT, 1 SBM, 2 BFSDIR, 3 empty FTX log, 4 BMT, 5
MISC, 6 `VD_ATTR`/`DMN_ATTR`/`DMN_MATTR`), BMT starting page 3; for v3 page
2 is BMT page 0 with reserved cells 0 BMT, 1 SBM, 2 BFSDIR, 3 empty FTX log,
4 `VD_ATTR`/`DMN_ATTR`/`DMN_MATTR`, 5 MISC. `BSR_XTNTS` extent maps cover all
reserved files; BMT pages hold 28 mcells each (fileset tag-dir primary cell
pointing to a chained `BSR_BFS_ATTR` cell, tag 1 frag file, tag 2 root
directory, then one primary mcell per file/dir/symlink with `BSR_XTNTS` +
`BMTR_FS_STAT`). Sparse files with more than two extent descriptors allocate
overflow mcells chained through `BSR_XTNTS.chain_mcid` and
`BSR_XTRA_XTNTS` records (up to 32 descriptors each). The fileset frag file
(tag 1) holds real 1 KiB slot data when tails are emitted. BFSDIR tag
directory page, fileset tag directory pages and data/frag/SBM pages follow.
Directory data uses variable entries packed into 512-byte blocks inside
8192-byte pages, with `.`/`..`, free entries, and the 12-byte page trailer
(`pageType = 1`). Empty files use a terminator-only extent map.

Supported tree items: regular files, directories, symlinks (symlink target is
stored as the file content or inline; `st_mode` has `S_IFLNK`), character and
block devices (`Major`/`Minor` from the universal items, `st_rdev` at
`BMTR_FS_STAT` offset 12 encoded `(major<<8)|minor`; major 0..0xFFFFFF, minor
0..255), FIFOs and sockets. Items sharing `HardlinkId` (regular files) are
written once: the first name owns the canonical mcell/data/frag and gets
`st_nlink = number of names`; every later name is only a directory entry with
the same tag (so AdvFS hardlinks resolve to one inode). Nested directories and
multi-page directories are supported. Mode permission bits, uid/gid and
timestamps are written to `BMTR_FS_STAT`. The writer rejects names longer than
255 UTF-8 bytes or with `/`/NUL, duplicate names, invalid device numbers, and
configs that do not fit the requested volume.

## Verification

- `NyaFsTests/AdvfsTests.cs` — **12 tests**:
  - ODS v3 single-volume real image: tree (`.tags`, quota files, `subdir`,
    `random_1k.bin`, `random_4k.bin`, `sparse_test.bin`), modes/uid/gid/
    timestamps, nested `subdir/nested_8k.bin`, POSIX `cksum` verification of
    all data (including 66560-byte sparse file), root item, directory
    identity, missing paths;
  - ODS v4 single-volume real image: same tree/checksums/modes with v4
    contents;
  - plugin detection + `ReadToFs` import into the universal filesystem for
    both versions;
  - clone fallback on v3 and v4 clone images (`clone_snap` fileset selected
    via constructor): `original_data.bin` and `unchanged.bin` cksums;
  - multi-volume striped real v3 and v4 domains (`test_stripe_vol1/2`):
    `VolumeCount=2`, `DeclaredVolumeCount=2`, root entries, stripe file
    sizes/cksums, concatenated `vol1+vol2` auto-split, plugin detect +
    `ReadToFs` import, cross-version/different-domain volume mix rejected;
  - writer ODS v4 round-trip: regular files (small/large/multi-page/empty),
    symlink, nested directory, empty directory, modes/uid/gid/timestamps,
    directory identities, plugin options `advfs.name`/`advfs.size` + `ReadToFs`
    import;
  - writer ODS v3 round-trip via `advfs.version=3` (same features + import);
  - writer sparse/frag test: `FileRanges` holes (multi-extent overflow chain
    for alternating 8-page file), all-hole file, generated holes with
    `sparse-files=true`, small/partial/symlink frag tails (`frag_type`/
    `frag_page_offset` verified via reader `TryGetFragInfo`), large tail
    kept in extent, dense mode (`frag-tails=false`, `sparse-files=false`) and
    plugin options;
  - writer with 260 files: multi-page directory and multi-page BMT, all names
    present, sampled contents match;
  - writer inline/hardlink/special test (v3 and v4): `BMTR_FS_DATA` for
    files/symlinks 1..256 B in primary (<=88 B) or extra chained mcell,
    257 B falls back to frag; `HardlinkId` shares one tag and `nlink=2`
    across directories; char/block `rdev` decode (`1:3`, `8:1`), FIFO/socket
    types/modes; inline disabled and plugin `inline-data` option; invalid
    device major/minor rejected;
  - option validation/rejects (bad name/size/version, duplicate names,
    invalid device numbers, too-small volume, >255-byte name);
  - rejection of bad magic / unsupported version / missing fileset.
- Fixtures: `NyaFsTests/Fixtures/advfs/advfs-v3-single.vdisk.gz`,
  `advfs-v4-single.vdisk.gz`, `advfs-v3-clone.vdisk.gz`,
  `advfs-v4-clone.vdisk.gz`, `advfs-v3-stripe-vol1.vdisk.gz`,
  `advfs-v3-stripe-vol2.vdisk.gz`, `advfs-v4-stripe-vol1.vdisk.gz`,
  `advfs-v4-stripe-vol2.vdisk.gz` (real 64 MiB Tru64 AXPbox test images from
  the `aspann/advfs-fuse` GPL-2.0 test corpus, gzip-compressed for the repo).
- Expected POSIX `cksum` values are the Tru64 reference values from the
  `advfs-fuse` test suite (checked against `advfs-tool`, and all reader data
  reads matched checksums and sizes).
- Generated v4 and v3 images validated externally with the independent
  `advfs-tool --info`, `--list` and `--list -r` (correct fileset/name, root
  and nested entries, modes, uid/gid, sizes, symlink target, timestamps,
  hardlink nlink=2, char/block/fifo/socket listing types) and with a C program
  built on the `advfs-fuse` reader library reading inline, frag-tail and
  sparse files (`hello.txt` 12 B, `large.bin` 25000 B with 424-byte frag
  tail, `empty.bin`, inline symlink, nested file, `sparse_multi.bin` 65536 B
  with alternating data/hole pages and overflow xtra cell); all sizes and
  POSIX cksums matched (e.g. sparse cksum `2343797495`).

## Limitations

- Writer emits fresh **ODS v3/v4** single-volume images only (no in-place
  modification); one fileset (`advfs.name`). Sparse files are stored dense or
  with `Hole`/`Unwritten` ranges as sparse extents (no unwritten flag in
  AdvFS); inline data only for non-sparse files/symlinks 1..256 bytes; frag
  tails support 1..7 KiB tails (larger sub-page tails remain in extents);
  hardlinks are supported for regular files (`HardlinkId`), special nodes are
  emitted with the documented 32-bit `(major<<8)|minor` rdev convention.
- Reader supports multi-volume/striped domains via a volume list or
  concatenated volumes (`cat vol1 vol2 > domain.bin`) through the plugin/Auto
  split (up to 8 volumes). Mixing volumes from a different domain/version is
  rejected; missing member volumes make affected reads fail with
  `IsComplete=false`.
- ODS v3/v4 only. No deleted-entry recovery, no xattrs/ACLs/quotas, V4
  indexed directories are scanned linearly (same as the reference reader),
  and `ReadDevice` uses the same `(major<<8)|minor` rdev convention (external
  `advfs-tool` does not print rdev to cross-check device encoding).
- Clone fallback is one level (clone of clone pages zero-fill).
- Volume offset / BSD disklabel partition selection is not exposed by the
  plugin (feed the volume/partition bytes directly).

## Sources

- [`aspann/advfs-fuse`](https://github.com/aspann/advfs-fuse) — 2026
  read-only FUSE driver and forensics CLI, GPL-2.0; source of the format
  details and real test images used here.
- [`mmpg-x86/AdvFS`](https://github.com/mmpg-x86/AdvFS) — 2026 Linux/NetBSD
  port with on-disk format docs, `mkfs`, `fsck`, `advfsdb` and log replay;
  useful oracle for a future writer.
- [`TheSledgeHammer/AdvFS`](https://github.com/TheSledgeHammer/AdvFS) — HP
  GPL-2.0 AdvFS source release.
