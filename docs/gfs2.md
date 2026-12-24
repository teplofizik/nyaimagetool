# GFS2 (Red Hat Global File System 2)

GFS2 volumes are read and written (`fs.gfs2`, alias `redhat-gfs2`). The writer
builds a fresh single-node (`lock_nolock`) volume with one journal; the layout
matches what `mkfs.gfs2` creates for the same geometry, which `fsck.gfs2`
accepts.

## On-disk layout (writer)

- 4 KiB blocks, one 8 MiB journal, `lock_nolock`, fresh image only.
- The superblock is at block 16 (64 KiB); the system inodes use the mkfs
  numbering: master directory 2, `jindex` 3, `per_node` 4, `inum` 8,
  `statfs` 9, `rindex` 10, `quota` 11, root 12, `journal0` 13.
- RG0 is laid out like mkfs: the journal dinode, five indirect blocks, 2048
  journal data blocks, then the master directory and `jindex`; the rest of the
  volume is split into 8 MiB resource groups.
- Resource groups carry `rg_header` (magic `0x01161970`, `rg_free`,
  `rg_dinodes`, `rg_skip`, `rg_igeneration`), `rg_bitbytes` bitmaps and a
  zlib-CRC32 `rg_crc`; the `rindex` lists every group.
- Dinodes: `di_mode/uid/gid/nlink/size/blocks`, `di_height`/`di_depth` with
  pointer trees (stuffed and indirect), `di_major`/`di_minor`, timestamps.
- Directories: stuffed and exhash (`lf_depth`/`lf_entries`, bucket-correct
  hash tables, leaf blocks), `.`/`..`, names up to 255 bytes.
- Symlinks: stuffed while they fit, otherwise extent-backed. Character/block
  devices, fifos and sockets are written with the usual inode fields.
- `statfs`, `inum` and `quota` are kept consistent with the actual usage; the
  journal has valid log headers (zlib `lh_hash` over the first 48 bytes with
  `lh_hash` zeroed, raw CRC32C `lh_crc` over the block after `lh_crc` including
  `lh_addr`/`lh_jinode`, `UNMOUNT|USERSPACE`).
- Volume size: `FsSize` / `fs-size`, otherwise content + 1 MiB; minimum
  32 MiB (accepted by mkfs), maximum 2 GiB.

## Reading

- Superblock, `rindex` and multiple resource groups; dinodes.
- Pointer trees (`di_height`/`di_depth`, holes), stuffed and exhash
  directories including leaf chains, stuffed/extent symlinks, devices,
  fifos/sockets, uid/gid/mode and root mode.
- `IsComplete` and directory identity are exposed for the universal model.
- Journal replay (`Gfs2JournalReplay`): the `journal0` dinode from `jindex` is
  mapped through its pointer tree; the newest valid log header is found by the
  GFS2 binary-search / forward-scan algorithm (`lh_hash`/`lh_crc` validation,
  `lh_blkno` match, sequence comparison, clean when `GFS2_LOG_HEAD_UNMOUNT`).
  For a dirty journal the active region `[lh_tail, lh_blkno)` is scanned twice:
  pass 0 collects `GFS2_LOG_DESC_REVOKE` tags (descriptor block plus following
  `LB` meta blocks) with the newest-revoke-wins / wrap rule, pass 1 applies
  `GFS2_LOG_DESC_METADATA` (magic-checked) and `GFS2_LOG_DESC_JDATA`
  (restoring `GFS2_MAGIC` when the escaped flag is set) to an in-memory copy of
  the image. Log headers inside the active region are validated and skipped.
  The reader exposes `JournalPresent/JournalDirty/JournalReplayed/
  JournalReplayedBlocks/JournalError`; any parse/replay error sets
  `JournalError` and `IsComplete=false` and falls back to the committed image
  without mutating the caller's buffer.

## Options and usage

```yaml
schema: 1
format: gfs2
size: 64M
options: { gfs2.name: NYAGFS2 }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 64M
store rootfs.img ramfs gfs2
```

## Verification

- `NyaFsTests/Gfs2Tests.cs` — 17 tests: reading real `mkfs.gfs2` images
  (32/48/64 MiB), empty volume, round-trip, nested directories, 300+ entry
  directory, multi-MB multi-extent file, symlinks, devices/fifo/socket,
  `CheckFilesystem` rejects and the `store` pipeline.
- `NyaFsTests/Gfs2JournalTests.cs` — 4 tests: dirty journal replay (metadata
  replay, revoke of a later metadata update, JDATA with magic escaping/plain,
  resulting uid/gid/mode and contents, caller buffer unchanged), clean base
  and real mkfs fixture, plugin import, and corrupt descriptor fallback.
- Oracle (`fsck.gfs2` + `gfs2_edit` in WSL; no kernel mount):
  - `fsck.gfs2 -n` clean on 32/64/128 MiB full trees, empty, multi-extent and
    CLI-built images (the 128 MiB image has 17 resource groups);
  - the dirty fixture is reported as `Journal #1 ("journal0") is dirty` by
    `fsck.gfs2 -n`; `fsck.gfs2 -y` reports `jid=0: Replayed 2 of 2 journaled
    data blocks` and `jid=0: Replayed 1 of 2 metadata blocks`, then completes
    with all passes clean;
  - an independent Python checker (`check_gfs2.py`, no NyaFs code) verifies
    superblock/RG/bitmap consistency, `rindex`, link counts, `statfs`/`inum`,
    journal headers, directory hashes/buckets and the SHA-256 of every file —
    331 files, 8 resource groups, multi-run files, 600/1499-byte symlinks,
    char `1:3`, block `8:1`, fifo, socket, uid/gid/mode;
  - `store out.img ramfs gfs2` produces an fsck-clean image; the checker
    verifies its files byte-for-byte.
- Fixtures: `NyaFsTests/Fixtures/gfs2/gfs2-{32m,48m,64m}.img.gz` and the
  journal replay pair `gfs2-journal-base.img.gz` / `gfs2-journal-dirty.img.gz`
  (generator `tools/make_gfs2_journal_fixture.py`).

## Limitations

- Fresh volumes only; journal replay covers the single `journal0` journal
  (metadata, journaled data, revokes, escaping, wrap); statfs updates and
  cleaning/writeback of the journal are not written back. No hardlink identity
  (hardlinks become separate files), no xattr reader/writer, no
  sparse/unwritten writer.
- Exhash tables that spill into journaled-data blocks (`di_depth >= 9`) and
  very long leaf chains are implemented but not fsck-tested; ordinary large
  directories (depth 1–3, multiple leaves) are clean.
- The 2 GiB upper bound is a management limit and is not fsck-tested
  (validation covered 32–128 MiB).
- Fixed 8 MiB journal and one journal; `lock_dlm`/multi-node layouts are not
  supported.
- Resource-group target is 8 MiB (smaller than mkfs's default planning target)
  and is accepted by `fsck.gfs2`; it deliberately makes large files span
  groups.
- Sockets are supported by the builder, but `BaseFsWriter` does not dispatch
  them, so the `store` pipeline drops sockets (same gap as for other filesystems).
Manual reference generation and verification commands: [oracles.md](oracles.md).
