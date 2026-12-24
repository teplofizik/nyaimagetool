# UBIFS

`NyaFs` supports both forms of UBIFS images:

- raw UBIFS volume (UBIFS nodes start at offset 0);
- UBI container with one or more UBIFS volumes (`UBI#` headers).

Raw UBIFS is detected by the `0x06101831` node magic and the superblock node
type; the LEB size is read from the superblock. A raw image is written back as
raw, a UBI image as UBI.

To force the output form while writing:

```text
set ramfs ubifs.container ubi
set ramfs ubifs.container raw
store out.ubifs ramfs ubifs
```

The default is `ubi`. Existing raw images keep `raw` automatically after
`load`, so a simple `store <out>` repack preserves the container form.

## Multi-volume UBI (layout)

`build` can create a UBI container with several volumes in one node:

```yaml
schema: 1
format: ubi
options: { peb: 128K, page: 2K }
children:
  - name: rootfs
    kind: filesystem
    format: ubifs
    content: { dir: inputs/config_root }
  - name: kernel
    kind: raw
    volume-type: static
    content: { file: inputs/Image }
```

- `format: ubifs` + `content.dir` is packed as a raw UBIFS volume (dynamic);
  other children are static volumes (or `volume-type: static|dynamic`);
- `peb`/`block` and `page` set the UBI geometry; `total`/`size` pads the image
  with `0xFF`;
- `volume-id` and `autoresize` override per-volume defaults;
- compression for UBIFS volumes: `options: { compression: lzo|zlib|zstd }`.

A single-volume UBI is still detected as `ramfs/ubifs`; multi-volume UBI is
exposed as a container with one child per volume.

## Journal replay (dirty master)

`UbifsReader` implements `IReadCompleteness` and exposes `JournalPresent`,
`JournalDirty`, `JournalReplayed`, `JournalReplayedBlocks` (number of bud LEBs
replayed), `JournalError` and `IsComplete`. A volume is dirty when the newest
master node has `UBIFS_MST_DIRTY` (`flags & 1`).

- **Log scan**: starting at the master's `log_lnum` (log tail), the log ring
  `[3, 3 + log_lebs)` is scanned sequentially. The first log LEB must start
  with a valid commit-start node whose `cmt_no` matches the master; reference
  nodes (`UBIFS_REF_NODE`) add bud LEBs (`lnum`, aligned `offs`, journal head,
  requiring `lnum` in the main area and `jhead < jhead_cnt + 2`). The scan stops
  at an empty LEB, a wrapped LEB with an older `sqnum`, or after one ring pass.
- **Bud replay**: each referenced bud LEB is scanned from its start offset.
  Nodes are validated (magic, length, node CRC, padding/pad nodes) and turned
  into replay entries: inode (`nlink == 0` = deletion), data, dent/xent
  (target `inum == 0` = deletion, hash collision matched by parent + name),
  and truncation (`old_size`/`new_size`). Entries are sorted by `sqnum` and
  applied to the reader's in-memory tree:
  - inode add/update replaces the inode node; inode deletion removes the
    inode, its data nodes, hosted dents/xents and pointed xattr inodes
    (O_TMPFILE re-link check: if the newest inode entry is not a deletion,
    removal is skipped);
  - data add/update replaces the data node for `(inum, block)`;
  - dent/xent add/update replaces the entry with the same parent + name;
    deletion removes it;
  - truncation removes data nodes in the truncated block range
    `[ceil(new_size/4096), floor((old_size-1)/4096)]`.
- Any parse/validation/replay error sets `JournalError`, keeps the committed
  tree and makes `IsComplete` false. Replay never modifies the source image
  bytes.

## Verification

- `NyaFsTests/UbifsJournalTests.cs` — 4 tests: dirty replay (metadata/uid/gid/
  mode update, block data update, new file with two data blocks, dent/inode
  deletion, truncation, caller buffer unchanged), clean base, plugin import,
  corrupt log fallback with `IsComplete=false`.
- Fixtures: `NyaFsTests/Fixtures/ubifs/ubifs-journal-base.img.gz` (19-LEB raw
  writer image, `/hello.txt`, `/other.txt`, `/cut.txt`) and
  `ubifs-journal-dirty.img.gz`; generator `tools/make_ubifs_journal_fixture.py`.
- The WSL kernel has no `ubifs`/`ubi` modules and `fsck.ubifs` requires a
  `/dev/ubi` character device, so no kernel mount or fsck oracle was run; the
  dirty fixture and assertions follow the kernel `replay.c`/`log.c` state
  machine (references, bud scan, sequence-ordered entries).

## Limitations

- Journal replay is a read-only in-memory overlay: master/log/LPT/lprops/
  orphan/size-recovery writeback and journal cleaning are not performed.
- Strict node scanning: power-cut torn tails and per-min-I/O recovery of the
  last bud/log LEB are reported as errors (committed fallback, `IsComplete`
  false) rather than repaired. Authenticated (`AUTH`/HMAC) nodes are not
  verified.
- Master selection uses the existing root-index traversal; torn/mismatched
  master copies beyond picking the best readable tree are not recovered.
- Only the single log/master path above is replayed; xattr deletion is limited
  to value inodes referenced from the removed inode's xents.