# NTFS

NTFS 3.1 volumes are read and written (`fs.ntfs`, alias `ntfs`). The writer
builds a fresh "first clean snapshot" with standard metadata; it does not edit
an existing volume.

## Reading

The reader walks the MFT, follows attribute runs and directory indexes, and
exposes files, directories, symlinks/reparse points, device nodes and hardlinks
(as separate entries). It accepts 512-byte sectors and the usual 1-4 KiB
clusters.

Symbolic links are read from the `$REPARSE_POINT` (0xC0) attribute, resident or
non-resident, including `$ATTRIBUTE_LIST` extension records: the Windows
`IO_REPARSE_TAG_SYMLINK` (0xA000000C) and `IO_REPARSE_TAG_MOUNT_POINT`
(0xA0000003, junction) buffers, the WSL `IO_REPARSE_TAG_LX_SYMLINK`
(0xA000001D, version + UTF-8 target) and ntfs-3g's Interix `IntxLNK\1` form.
Link entries are reported as `SymLink` with size 0 and mode 0777; the raw
reparse data is never exposed as file content.

**Compressed files (LZNT1)** are decoded: a non-resident attribute with the
compressed flag (`0x0001`) and a `compression_unit` exponent (offset `0x22`)
is processed in units of `1 << compression_unit` clusters (typically 4 → 16
clusters = 64 KiB). A unit whose clusters are all allocated is copied raw
(NTFS stores incompressible units this way); a unit with a sparse tail is a
sequence of 4096-byte LZNT1 chunks (2-byte header: 12-bit length + signature 3
+ compressed flag `0x8000`; dynamic displacement/length bit split, LSB-first
flags, overlapping back-references), the rest of the unit is zero-filled, and
the last unit is clipped to the data size. Malformed streams stop decoding
safely and leave the remainder zero; compressed DATA in `$ATTRIBUTE_LIST`
extension records uses the same path.

### `$LogFile` journal replay

When `$LogFile` has a valid version 1.1 restart page and is dirty
(`client_in_use_list != LOGFILE_NO_CLIENT` and `RESTART_VOLUME_IS_CLEAN` is
clear), `NtfsReader` replays the journal into a copy of the image before
reading the MFT:

- the log stream is read from the MFT record 2 unnamed `$DATA` runlist;
- restart pages (0 and 1, MST update-sequence deprotected) give `oldest_lsn`,
  `client_restart_lsn`, terminal flags and `seq_number_bits`;
- record pages (`RCRD`, update-sequence deprotected) are scanned for standard
  log records; records are ordered by `this_lsn`;
- only records with `oldest_lsn < this_lsn <= client_restart_lsn` are
  considered, and a transaction is committed only when a committed
  `ForgetTransaction` record for the same transaction id exists (or the
  transaction id is zero); records of uncommitted/aborted transactions are
  ignored;
- redo actions update metadata in place: `UpdateResidentValue`,
  `UpdateNonResidentValue` (raw cluster ranges), `SetNewAttributeSizes`,
  `UpdateMappingPairs` (unchanged size) and bitmap
  `SetBitsInNonResidentBitMap`/`ClearBitsInNonResidentBitMap`. MFT targets
  are read/written through the update-sequence array and the action LSN is
  stored in the MFT record; committed records are applied to a `byte[]` copy,
  leaving the caller's image untouched.

Public state on `NtfsReader`: `LogPresent`, `LogDirty`, `LogReplayed`,
`LogReplayedActions`, `LogError` and `IsComplete` (`IReadCompleteness`). A
malformed log or an unsupported redo operation sets `LogError` and
`IsComplete=false` and falls back to the committed on-disk tree. A wiped-out
log (all `0xFF`, as produced by the writer and ntfs-3g) is treated as clean;
the writer still emits that clean form.

Limitations of replay: log file version 1.1 only (v2.0/fast-restart logs are
not replayed); log records must fit in a single page; undo data is not
applied (only committed redo actions); index-entry operations
(`AddIndexEntry*`, `UpdateFileName*`, `WriteEndOfIndexBuffer`), attribute
create/delete/resize, `InitializeFileRecordSegment` and other structural
actions return an error and fall back to the committed tree.

## Writing

A new volume is built from scratch:

- 512-byte sectors, **4 KiB clusters**, 1024-byte MFT records, 4096-byte index
  records.
- Metadata files: `$MFT` (records 0..15 plus user records), `$MFTMirr` (raw
  records 0..3), `$LogFile` (2 MiB of `0xFF` like `mkntfs`; the driver
  initializes it), `$Volume` (label, version 3.1, clean flags), `$AttrDef`,
  `$Bitmap`, `$Boot` (boot sector + zeros), `$BadClus` (sparse run over the
  volume), `$Secure` (`$SDS` stream + `$SII`/`$SDH` index roots), `$UpCase`
  (with named `$Info`), and `$Extend` (empty `$I30`; its children are left for
  Windows to create).
- `$AttrDef`, `$UpCase`, `$Secure:$SDS` and the `$SII`/`$SDH` resident index
  roots are format-constant blobs, shipped as embedded resources.
- `$Secure` contains the standard security IDs `0x100` (read) and `0x101`
  (modify). All inodes use the 72-byte `$STANDARD_INFORMATION` with
  `security_id = 0x100`.
- Files and directories: `$STANDARD_INFORMATION`, one Win32&DOS `$FILE_NAME`,
  unnamed `$DATA` (resident when it fits in the record, otherwise a single
  contiguous run), and for directories `$I30` `$INDEX_ROOT` +
  `$INDEX_ALLOCATION` + `$BITMAP`.
- Directory indexes use the standard B+ tree with promoted entries: a
  separator entry is a real file entry carrying a child VCN in the last 8 bytes
  of the entry, and directory entries are sorted by the `$UpCase`-folded name
  (shorter prefix first). The root directory also gets its `"."` entry. The
  index is one level deep for the usual case and grows additional levels for
  very large directories.
- Every MFT record and INDX block is protected by update sequence arrays; the
  boot sector is mirrored at the last sector of the volume.
- Runlists encode both run lengths and LCN deltas with signed minimal byte
  counts (some tools reject unsigned length bytes with the high bit set);
  multi-run `$MFT`/file mappings use `Lcn + (cluster - runVcn)` (a 1.25.0 fix
  for fragmented `$MFT`).
- **Symlinks** are written as `$REPARSE_POINT` on an MFT record with
  `FILE_ATTRIBUTE_REPARSE_POINT` (0x400), no unnamed `$DATA`, and a zero size.
  Tags: `lx` (default) = `IO_REPARSE_TAG_LX_SYMLINK` (`u32 2` + UTF-8 target),
  which ntfs-3g and WSL return byte-for-byte; `windows` =
  `IO_REPARSE_TAG_SYMLINK` (`\??\C:\...` substitute name, `flags=1` for
  relative links, print name = the original POSIX target). Data is resident
  while it fits, otherwise one contiguous non-resident run; >16 KiB is
  rejected. A symlink whose target resolves to a directory in the tree is
  written as a directory reparse record (empty `$I30`) so it can be traversed.
  Attributes are emitted in ascending attribute-type order (ntfs-3g requires
  it). Hardlinked symlinks share one record/reparse attribute.

Options:

- `label` — volume label (up to 32 UTF-16 characters).
- `ntfs.symlink-tag` — `lx` (default) or `windows`; see the symlink note above.

The image size comes from `Fs.FsSize` (`fs-size` / `set ramfs size`), with a
16 MiB minimum when unset (the writer grows the image if the content needs
more). Images are limited to 2 GiB (the writer returns a `byte[]`).

```yaml
schema: 1
format: ntfs
size: 32M
options: { fs-size: 32M, label: "rootfs" }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 32M
set ramfs ntfs.label rootfs
store rootfs.img ramfs ntfs
```

## Verification

- `NyaFsTests/NtfsWriterTests.cs` (6 tests): reader round-trip with resident and
  non-resident files, empty files/directories, a 200-character name and a
  300-entry directory (multi-block index tree), empty volume, symlink support,
  rejection of sockets/256-character names/too-small images, and the script
  `store` path.
- `NyaFsTests/NtfsSymlinkTests.cs` — 15 cases: absolute/relative/long (~4 KiB)/
  empty/nested targets, symlink-to-directory, symlink+hardlink, both tags,
  >16 KiB rejection, unknown-tag and type-mismatch rejection, the `store`
  pipeline (`set ramfs ntfs.symlink-tag ...`), reading real ntfs-3g fixtures
  (including an rw-mounted one that grew `$MFT` into two runs), and
  load→store→read. NTFS group: **34/34**.
- `NyaFsTests/NtfsCompressedTests.cs` — 4 tests: reading a real
  ntfs-3g-created compressed fixture (repetitive 20/64/130 KiB files,
  incompressible raw unit, mixed compressed/raw units, a raw 4 KiB LZNT1
  sub-block inside a compressed unit, sparse/zeros/empty files, nested dir,
  symlink, hardlink; bytes + SHA-256), load→store→read dense round-trip, LZNT1
  chunk boundary/malformed-stream safety tests. Fixture
  `Fixtures/ntfs/ntfs_compressed.img.gz`, generator
  `tools/make_ntfs_compressed_fixture.py`.
- `NyaFsTests/NtfsLogTests.cs` (4 tests): `$LogFile` replay. Fixtures
  `Fixtures/ntfs/ntfs-log-base.img.gz` (16 MiB NtfsWriter volume with
  `hello.txt` "hello ntfs", `big.bin` 8192 bytes, `dir/sub/note.txt`) and
  `ntfs-log-dirty.img.gz` generated by `tools/make_ntfs_log_dirty_fixture.py`
  (version 1.1 restart pages + a record page with a synced boundary sentinel,
  committed resident-value update of `hello.txt`, committed raw cluster update
  of `big.bin`, committed `ForgetTransaction` records and an uncommitted
  transaction on `note.txt`). Tests: replay (`hello.txt` -> "WORLD NTFS",
  `big.bin` first 5 bytes "WORLD", uncommitted `note.txt` unchanged, source
  image untouched), clean base/`ntfs_sample` fixtures, plugin import, corrupt
  log record -> `LogError`/`IsComplete=false`/committed fallback. NTFS group:
  **38/38**.
- `$LogFile` oracle (WSL, ntfs-3g 2022.10.3 `ntfsrecover`): `ntfsrecover -n -v`
  parses the synthetic dirty fixture as version 1.1, marks the log dirty,
  reports committed actions `UpdateResidentValue` + `UpdateNonResidentValue`
  (and aborted transaction/sentinel), and replays the same fixture to
  `hello.txt` = "WORLD NTFS", `big.bin` first 5 bytes "WORLD", `note.txt` =
  "nested note" (`ntfscat`), then resets the log to clean.
- Oracle checks in WSL with `ntfs-3g`/`ntfsfix`:
  - 32 MiB image with 404 files (2 MB text, 1 MB random data, 400-entry
    directory): `ntfsfix -n` clean, read-only mount, SHA-256 of every file
    matches the source tree. The same image mounted read-write accepts new
    files/directories and `ntfsfix -n` is still clean afterwards.
  - 256 MiB image with a 150 MB file: `ntfsfix -n` clean and the content
    matches.
  - Empty 16 MiB volume: `ntfsfix -n` clean and mounts with an empty root.
- `ntfsls` lists the volume; `ntfsinfo` reports version 3.1, cluster size
  4096 and the expected MFT/MFTMirr locations.
- Symlink oracle (WSL, ntfs-3g 2022.10.3): reference built by ntfs-3g itself
  (`mkfs.ntfs`, mount, `ln -s`, `setxattr system.ntfs_reparse_data`,
  junctions, WSL links) and rebuilt with our writer. `ntfsfix -n` clean for
  both tags; ro mount and `readlink` return `/target.txt`, `target.txt`,
  `/target_dir`, `../x/y` and 4000-character targets exactly (LX tag);
  regular-file SHA-256 matches. `ntfscat` of a link is empty and `ntfsinfo`
  shows `REPARSE_POINT` resident/non-resident as expected. A rw mount that
  creates new symlinks stays clean and our reader reads them back.
  Independent CLI check: 32 MiB image with abs/rel/dir/long/nested links,
  `ntfsfix -n` clean, `readlink` exact, `stat` reports symbolic links.
- Compressed-file oracle (WSL, ntfs-3g 2022.10.3): a 64 MiB volume created by
  `mkfs.ntfs -F -Q`, mounted `ntfs-3g -o loop,compression`, `/cdir` marked
  compressed with `setxattr system.ntfs_attrib = 0x800`, files written, then
  `ntfsfix -n` clean and SHA-256 recorded on a ro mount. Our reader exports
  every one of the 12 files with matching SHA-256 (e.g. `rep20k`
  `71a0d6aa…`, `chunkmix` `c7638cd1…`, `random200k` `39e32db7…`) and
  `readlink cdir/link` = `rep20k.bin`. The rebuilt dense image passes
  `ntfsfix -n` and ntfs-3g ro mount with all files matching; `ntfsinfo -F`
  shows DATA flags `0x0001`, `Compression unit: 4` and the expected
  compressed/raw/sparse run layouts.

## Limitations

- Only 4 KiB clusters (512-byte sectors) and images up to 2 GiB.
- No device nodes, fifos or sockets; extended attributes are not written.
  Directory reparse points/junctions are read as directories (`ReadLink` returns
  the target, but load→store degrades them to empty directories).
- The `windows` tag uses a fixed `C:` drive for absolute substitute names and a
  backslash path for relative ones; relative targets that do not exist in the
  volume make ntfs-3g report "unsupported reparse tag" (the mount stays
  healthy). The default `lx` tag is POSIX-oriented and not understood by
  Windows.
- `$Extend\$Reparse` index entries are not created (`ntfsfix -n` and ntfs-3g
  ro/rw are clean; no Windows `chkdsk` oracle was available).
- Non-resident `$REPARSE_POINT` is used above ~700 bytes (ntfs-3g-readable but
  unconventional for Windows); reparse data is capped at 16 KiB; attribute
  lists are followed one level.
- Compressed files are read (LZNT1, compression units); EFS encryption is not
  supported. The writer writes dense data only (no compressed or sparse
  output). Compression-unit exponents above 16 fall back to the plain reader.
- No quotas, USN journal or `$Extend` children (`$ObjId`/`$Quota`/`$Reparse`);
  archive hardlinks keep their identities via several FILE_NAME attributes.
- `$Secure` is limited to the two standard descriptors; all files use the
  read descriptor.
- `$LogFile` replay covers the supported in-place redo actions above;
  multi-page records, log v2.0/fast-restart, undo, attribute/index structural
  actions and non-MST variations are not replayed. The writer emits a clean
  `0xFF` `$LogFile`.
- The MFT bitmap fits one cluster, so the record count is limited to about
  32k entries.
Manual reference generation and verification commands: [oracles.md](oracles.md).
