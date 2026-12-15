# OCFS2 (Oracle Cluster File System 2)

OCFS2 volumes are read and written (`fs.ocfs2`, alias `oracle-ocfs2`). The
writer produces a fresh **max-compat** volume (no incompatible features), the
same shape `mkfs.ocfs2 --fs-feature-level=max-compat --fs-features=nobackup-super`
creates; the reader also handles normal `mkfs.ocfs2` images with the default
feature set.

## On-disk layout (writer)

- 4 KiB blocks and clusters, one node slot. The `ocfs1` header occupies blocks
  0–1, the superblock is block 2, the first cluster-group descriptor block 3,
  the global-inode chain group blocks 4–17, the slot-0 inode group starts at
  block 18, followed by data.
- Root inode 5 and system-directory inode 6. The system directory holds the
  mandatory files: `bad_blocks` (7), `global_inode_alloc` (8), `slot_map` (9),
  `heartbeat` (10), `global_bitmap` (11), `orphan_dir:0000` (12),
  `extent_alloc:0000` (13), `inode_alloc:0000` (14), `journal:0000` (15),
  `local_alloc:0000` (16) and `truncate_log:0000` (17); the root also contains
  `lost+found`.
- The journal is a real 4 MiB JBD2 file (`strict-journal-super`), the heartbeat
  file is 1 MiB, the slot map marks the single slot, and the chain allocators
  carry exact bitmaps. `Feature Compat` is `2` (`strict-journal-super`),
  `Feature Incompat` is `0` (or `8` — `local` — with the `local-mount` option),
  `Feature RO` is `0`.
- Files use extent lists (up to 243 records per inode, no extent blocks yet);
  directories grow one cluster at a time; fast symlinks are stored inline,
  longer ones use extents. Character/block devices, fifos and sockets are
  written with the usual inode fields.
- Volume size: `FsSize` / `fs-size`, otherwise content + 1 MiB; minimum
  12 MiB (what `mkfs.ocfs2` accepts), maximum 2 GiB. A loaded volume's
  `lost+found` is reused when writing back.

## Reading

- Superblock detection at `2 * {512, 1024, 2048, 4096}` (block size from the
  superblock), dinodes, extent lists and extent trees (`EXBLK01`, depth > 0).
- Inline-data directories/files, sparse holes and unwritten extents (read as
  zeroes), fast and extent-backed symlinks, devices (`new_decode_dev`), fifos
  and sockets, `META_ECC` directory trailers.
- Inline xattrs (and a non-tree xattr block) are exposed as
  `FilesystemEntry.Xattrs` / `IRootXattrs`; root uid/gid/mode are preserved.
- Indexed directories are read through their unindexed extent blocks — the dx
  tree is only an accelerator and is not needed for `readdir`.

## Options and usage

```yaml
schema: 1
format: ocfs2
size: 64M
options: { ocfs2.name: NYAOCFS2, ocfs2.local-mount: false }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 64M
store rootfs.img ramfs ocfs2
```

## Verification

- `NyaFsTests/Ocfs2Tests.cs` — 20 cases (19 fast + 1 heavy): reading real
  `mkfs.ocfs2` images (default features and 1/2/4 KiB blocks), empty volume,
  round-trip, nested directories, 320-entry directory, multi-MB multi-extent
  file, extent tree with unwritten range, symlinks, devices/fifo/socket,
  inline xattrs, `local-mount`, rejects and the `store` pipeline.
- Oracle (`fsck.ocfs2` 1.8.9, `debugfs.ocfs2` in WSL; no kernel mount):
  - `fsck.ocfs2 -fn` — “All passes succeeded.” for the compat/tree/xattr
    fixtures, real default `mkfs.ocfs2` images with 1 KiB/2 KiB/4 KiB blocks,
    a 160 MiB writer volume with two cluster groups, the `local-mount` variant
    and the CLI-built image;
  - `debugfs.ocfs2` lists every item type (`srw`, `crw`, `brw`, links, dirs)
    and `cat` reproduces every file byte-for-byte (including a 3 MiB pattern
    file and the zero-filled unwritten range);
  - `debugfs.ocfs2 -R stats` shows `Feature Compat: 2`, `Incompat: 0`, the
    expected label/UUID/geometry; extent trees and `slotmap` match.
- Fixtures: `NyaFsTests/Fixtures/ocfs2/ocfs2-{compat,tree,xattr,default,default-b1024,default-b2048}.img.gz`.

## Limitations

- The writer has no extent blocks: more than 243 extents in one inode is
  rejected with a clear error.
- No xattr writing (rejected by `CheckFilesystem`), no inline-data, sparse or
  unwritten creation, no indexed-directory creation, no hardlink identity and
  no journal replay.
- Only 4 KiB block/cluster volumes are written; the reader supports 1/2/4 KiB
  block images.
- `BaseFsWriter` does not dispatch sockets, so the `store` pipeline drops them
  (the builder and reader support sockets; the same gap exists for HFS+/JFS).
- Indexed-directory reading is index-agnostic and was not exercised on a real
  dx image (no tool can create one without mounting OCFS2).
Manual reference generation and verification commands: [oracles.md](oracles.md).
