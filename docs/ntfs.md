# NTFS

NTFS 3.1 volumes are read and written (`fs.ntfs`, alias `ntfs`). The writer
builds a fresh "first clean snapshot" with standard metadata; it does not edit
an existing volume.

## Reading

The reader walks the MFT, follows attribute runs and directory indexes, and
exposes files, directories, symlinks/reparse points, device nodes and hardlinks
(as separate entries). It accepts 512-byte sectors and the usual 1-4 KiB
clusters.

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
  counts (some tools reject unsigned length bytes with the high bit set).

Options:

- `label` — volume label (up to 32 UTF-16 characters).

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

- `NyaFsTests/NtfsWriterTests.cs` (5 tests): reader round-trip with resident and
  non-resident files, empty files/directories, a 200-character name and a
  300-entry directory (multi-block index tree), empty volume, rejection of
  symlinks/devices/fifos/sockets/256-character names/too-small images, and the
  script `store` path.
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

## Limitations

- Only 4 KiB clusters (512-byte sectors) and images up to 2 GiB.
- No symlinks, reparse points, device nodes, fifos or sockets; files and
  directories only. Extended attributes are not written.
- No compression, encryption, sparse user files, quotas, USN journal,
  `$Extend` children (`$ObjId`/`$Quota`/`$Reparse`) or hardlink identity;
  archive hardlinks become separate files.
- `$Secure` is limited to the two standard descriptors; all files use the
  read descriptor.
- The MFT bitmap fits one cluster, so the record count is limited to about
  32k entries.
Manual reference generation and verification commands: [oracles.md](oracles.md).
