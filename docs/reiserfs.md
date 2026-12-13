# ReiserFS 3.6

ReiserFS 3.6 is read and written (`fs.reiserfs`, aliases `reiserfs3`,
`reiserfs-3.6`). The writer builds a fresh volume; it does not edit an existing
one. ReiserFS 3.5 is read partially (stat data v1 and v1-keyed items) but is not
validated; 3.5 writing is not supported.

## On-disk layout (writer)

- 4096-byte blocks. The superblock is at block **16** (offset 64 KiB, magic
  `ReIsEr2Fs`, `s_version = 2`); the journal starts at block 18 and is 8193
  blocks (header + data) as `mkreiserfs` writes it; the root block follows the
  journal.
- Bitmap blocks start at block 17 and continue every 32768 blocks; free-block
  and free-object counts, the objectid map and the tree height are kept exact.
- B+tree with internal nodes and leaves; 24-byte item headers with v2 keys
  `(dir_id, objectid, offset, type)`; leaves hold item bodies (and, in v1
  layout, the item headers at the end of the leaf).
- Directories use v1 directory items with `reiserfs_de_head` entries and the
  **r5** hash; `.`/`..` included. Files use stat data plus a direct tail for
  small contents, and indirect items pointing at unformatted nodes for larger
  files (the kernel tail policy). Symlinks use stat data plus a direct item;
  character/block devices store their rdev in stat data; fifos and sockets use
  the usual stat data.
- uid/gid/mode, link counts, timestamps and `s_umount_state` are written; a
  fresh volume is marked clean.
- Volume size: `FsSize` / `fs-size`, otherwise content + slack; minimum
  64 MiB (the default 8193-block journal does not fit in 32 MiB), maximum
  2 GiB − 1 MiB. Fixed 4096-byte blocks and r5 hash.

## Reading

- Superblock at 64 KiB (magic `ReIsEr2Fs`), spread bitmaps, journal metadata,
  B+tree walk (leaves and internal nodes), v1/v2 keys.
- Stat data (3.5/3.6), directory items, direct tails, indirect/unformatted
  data, symlinks, character/block devices, fifos/sockets, uid/gid/mode and
  root information.
- Reads real `mkreiserfs` images (empty and populated references) and writer
  output.

## Options and usage

```yaml
schema: 1
format: reiserfs
size: 64M
options: { reiserfs.name: NYAREISER }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 64M
store rootfs.img ramfs reiserfs
```

## Verification

- `NyaFsTests/ReiserfsTests.cs` — 21 tests (18 fast + 3 heavy): reading real
  `mkreiserfs` fixtures (empty and populated), empty volume, round-trip,
  nested directories, 320/777-entry directories, 3/11/12 MiB files, a
  25 000-entry directory (tree height 3), two bitmaps (160 MiB), symlinks,
  char/block/fifo/socket, uid/gid/mode, rejects and the `store` pipeline.
- Oracle: `reiserfsck --check -y -f` (openkylin/reiserfsprogs 3.6.27, built in
  WSL) reports **“No corruptions found”** on every writer image: empty,
  roundtrip, bigvol (128 MiB), huge (11 MiB file, 2817 unformatted nodes), many
  (777 entries), deeptree (25 000 entries, 757 leaves/6 internals), twobitmaps
  (160 MiB, bitmap at block 32768), from-fixture and the CLI `store` image.
  `debugreiserfs -d` shows format 3.6, r5, journal 8193 at block 18, the
  expected tree height and “Filesystem is clean”.
- An independent Python checker (`check_reiserfs.py`, no reiserfsprogs code)
  parses the superblock, bitmaps, the full B+tree (sorted keys, child sizes,
  separators), stat data, directory dehs/hashes/locations, item bodies, tail
  policy, block accounting, reachability and **SHA-256 of every file**;
  `RESULT: OK` on all images above (340/779/2/308/25 002 objects).
- No kernel mount is possible (ReiserFS was removed from Linux 6.18), so
  content is verified through the checker plus `reiserfsck` semantics.

## Limitations

- No journal replay; the writer always produces a clean volume with a valid
  empty journal.
- No hardlink identity (hardlinks become separate files), no xattrs/ACLs
  (rejected on write), no 3.5 writer.
- ReiserFS 3.5 reading is implemented but untested (no 3.5 fixture).
- Symlink targets are limited to 4048 bytes (one direct item); empty targets
  are rejected.
- Fixed 4096-byte blocks, r5 hash only, 64 MiB minimum, ≤ 2 GiB − 1 MiB.
- `fsck` requires each indirect/directory item to be preceded by its stat data,
  so every extra indirect or directory item starts a new leaf: one leaf per
  ~4 MiB of file data or ~126 directory entries. Functional, not space-optimal.
- Timestamps are preserved from the universal model (stat-data mtime/ctime);
  the root uses the build time. The objectid map is one contiguous
  `[1, N+1)` interval.
- `store` writes a fresh volume, it does not edit a ReiserFS image in place.
Manual reference generation and verification commands: [oracles.md](oracles.md).
