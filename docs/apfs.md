# APFS

APFS is Apple's file system. The reader parses APFS containers/volumes and the
writer builds fresh populated volumes: files, directories, symlinks,
devices/fifo/socket, uid/gid/mode, inline xattrs and extent-backed (stream)
xattrs.

`fs.apfs` (aliases `apfs`, `apple-apfs`).

## Writing

- 4096-byte blocks; `NXSB` container superblock at block 0 with valid
  Fletcher-64 checksums; checkpoint superblock/map, reaper, spaceman, free
  queues, CIB/IP bitmap, allocation bitmap, container object map, volume
  superblock `APSB`, volume object map.
- Catalog B-tree: inode records (mode/uid/gid/nlink/size/timestamps),
  directory records with hashed names (NFD hash), dstream records, file
  extents, xattr records; extentref tree; object map and checkpoint kept
  consistent; `fs_alloc_count` and volume counts exact.
- Files: data extents, multiple extents for large files (the `apfs.extent-blocks`
  option controls fragmentation for tests), exact logical and allocated sizes,
  empty files, dstream-id refcount records.
- Directories: arbitrary entries (300+ tested), no stored `.`/`..` (APFS uses
  parent/name), multi-node catalog trees.
- Symlinks: `com.apple.fs.symlink` xattr target, short and long (up to
  3804 bytes).
- Devices: `S_IFCHR`/`S_IFBLK` plus the `rdev` extended field (Darwin
  `(major << 24) | minor`); fifos and sockets.
- Xattrs on files, directories, the root and symlinks. Values up to 3804 bytes
  use the inline record when it fits a catalog node; larger values are stored
  as an APFS data stream: an xattr record with the stream flag and dstream id,
  file-extent records for the xattr stream and `NEW` extentref entries. Xattr
  streams get no `DSTREAM` refcount record (apfsck requires them to be
  unshared, as macOS stores them). Values larger than the volume are rejected.
- Volume size 512 KiB – 2 GiB − 4096, label option (`apfs.name`).

```yaml
schema: 1
format: apfs
size: 64M
options: { apfs.name: MYVOL }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 64M
set ramfs apfs.extent-blocks 4
store rootfs.img ramfs apfs
```

## Reading

- `NXSB` detection at block 0, Fletcher-64 verification, checkpoint descriptor
  scan for the newest superblock.
- Container object map, `APSB` volume superblock, volume object map (`oid,xid`
  selection), physical/virtual B-tree roots.
- Generic B-tree traversal (root/node headers, `kvloc`/`kvoff`, fixed and
  variable keys/values, `btree_info`).
- Catalog records: inodes and extended fields (name, dstream size, rdev),
  directory records (hashed and unhashed names), file extents, dstream records,
  xattrs; root/private-dir resolution, `Read`, `ReadLink`
  (`com.apple.fs.symlink`), `ReadDevice`, `ReadDir`, `TryGetRootFsItem`,
  directory identity and `IReadCompleteness`; per-entry inline xattrs are
  exposed through `FilesystemEntry.Xattrs`.
- Only the first volume is loaded. Encrypted extents (`crypto_id != 0`),
  snapshots and multi-volume layouts are reported as incomplete rather than
  decoded.

## Verification

- `NyaFsTests/ApfsTests.cs` — 19 tests: reading real `mkapfs` 1 MiB/4 MiB
  fixtures (label, root/private-dir), empty container writer, populated
  round-trip (reader → universal model → rebuild), 300-entry directory, 6 MiB
  file with 96 extents, short/long symlinks, char 1:3 / block 8:1 / fifo /
  socket, uid/gid/mode, inline xattrs, 1 MiB + 10 KiB stream xattrs on a file,
  directory, symlink and root, 12 dirs × 2 stream xattrs with one-block
  extents, `extent-blocks`, rejects (missing parent, xattr name >255, value
  larger than the container, too small container) and `store ... apfs`.
- Oracle: `apfsprogs` (`mkapfs`, `apfsck -cuw`, `apfs-label`) built in WSL.
  `apfsck -cuw` is clean on `empty`, `four`, `store`, `populated`, `many`,
  `extents`, `xattrs`, `plugin-populated`, `acc32/64/128` (32/64/128 MiB with
  an 8 MiB file, 300-entry dir, symlinks, char 1:3, block 8:1, fifo, socket,
  xattr) and the CLI `cli.img`; labels are correct.
- Content: an independent Python checker (Fletcher-64 checksums,
  container/volume omaps, catalog/extentref trees, inode↔dentry consistency,
  dstream vs extent lengths, xattrs, extents, SHA-256) verifies 302 files on
  each of `acc32/64/128` (plus 9 large xattrs per image), 5 on `populated`, 1
  on `extents`, 300 on `many`, 2 on `xattrs`, 5 stream xattrs on
  `xattrs-large`, 3 on `plugin-large-xattr` and 2 on `plugin-populated`, with 0
  errors; the reader round-trip agrees. `apfs-fuse` was not available (no
  FUSE/network), so mount-time semantics beyond `apfsck` remain unverified.

## Limitations

- No snapshots, clones, encryption, multi-volume output, hardlink identity,
  resource forks or compressed/sparse files.
- Xattr streams are single-dstream, non-cloned, non-sparse and non-preallocated;
  the reader materializes a stream in RAM and caps it at `int.MaxValue`.
  Reserved names such as `com.apple.decmpfs` are written verbatim (apfsck may
  complain about their semantics).
- Hashed names use .NET FormD for the APFS NFD hash; exotic code points whose
  normalization tables differ from apfsck's may be a theoretical risk.
- Sockets are supported by the builder/reader, but `BaseFsWriter`'s universal
  walk does not forward sockets, so `store` from a loaded tree skips them.
- `GetFilesystemImage` returns a `byte[]`; the 2 GiB edge was not exercised.
- 4096-byte blocks only; apfsprogs is GPL-2 and used only as a reference/oracle.
