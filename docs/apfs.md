# APFS (stage 1: container + empty volume)

APFS is Apple's file system. This is the **first stage**: a container/volume
reader and a writer for a fresh **empty** APFS container (equivalent to
`mkapfs`). Arbitrary files, directories, snapshots and clones are not written
yet.

`fs.apfs` (aliases `apfs`, `apple-apfs`).

## Writing (empty container)

- 4096-byte blocks; `NXSB` container superblock at block 0 with valid
  Fletcher-64 checksums.
- Checkpoint superblock/map, reaper, spaceman, free queues, CIB/IP bitmap,
  allocation bitmap, container object map, volume superblock `APSB`, volume
  object map, and an empty catalog (root and `private-dir`), empty
  extentref/snapmeta trees.
- Label option (`apfs.name`), minimum 512 KiB, maximum **2 GiB − 4096**
  (the builder returns a `byte[]`).
- The result must pass `apfsck -cuw`; `apfs-label` reports the label.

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
  directory records (hashed and unhashed names), file extents, dstream
  records, xattrs; root/private-dir resolution, `Read`, `ReadLink`
  (`com.apple.fs.symlink`), `ReadDevice`, `ReadDir`, `TryGetRootFsItem`,
  directory identity and `IReadCompleteness`.
- Only the first volume is loaded. Encrypted extents (`crypto_id != 0`),
  snapshots and multi-volume layouts are reported as incomplete rather than
  decoded. For an empty `mkapfs` volume `ReadDir("/")` exposes the synthetic
  volume entries `root` and `private-dir` (object id 1).

## Verification

- `NyaFsTests/ApfsTests.cs` — 10 tests: reading real `mkapfs` 1 MiB/4 MiB
  fixtures (container/volume label, root/private-dir), empty container writer
  (`apfsck`-clean), round-trip, label handling, rejects (too small, bad label,
  unsupported content) and `store ... apfs`.
- Oracle: `apfsprogs` (`mkapfs`, `apfsck`, `apfs-label`) built in WSL.
  `apfsck -cuw` is clean for writer outputs at 512 KiB, 1/4/8/32/64/128/256/
  512/1024/2047 MiB; `apfs-label` shows the requested labels. `mkapfs`-made
  1 MiB/4 MiB images are read by the C# reader.
- An independent local checker (`check_apfs.py`, not shipped) confirms NXSB and
  B-tree checksums, volume label/block count, catalog contents (2 inodes,
  4 records) and the IP/container bitmap geometry.

## Limitations

- Writer: empty single volume only; no files, directories, symlinks, devices,
  xattrs, hardlinks, snapshots, clones, encryption or multi-volume output.
- Reader: file data/extents, symlinks and xattrs are implemented but could only
  be exercised against empty `mkapfs` images; there is no populated APFS
  fixture in the corpus.
- Maximum writer size is 2 GiB − 4096; 4096-byte blocks only.
- `apfsprogs` is GPL-2; it is used only as a reference/oracle, no code is
  copied.
