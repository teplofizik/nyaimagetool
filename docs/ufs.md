# UFS1 / FFS

UFS1 (the BSD Fast File System layout) is read and written (`fs.ufs`, aliases
`ufs1`, `ffs`, `freebsd-ufs`). UFS2 is detected and rejected; the writer and the
verified reader target UFS1.

## On-disk layout (writer)

- 8 KiB blocks, 1 KiB fragments (8 fragments per block), 128-byte
  `ufs1_dinode` inodes.
- The superblock is at offset 8192 (`SBLOCK_UFS1`, magic `0x011954`); a copy is
  written in every cylinder group at `cgbase + 16`. `fs_csaddr`/`fs_cssize`
  describe the cylinder-group summary area; `fs_volname` carries the label.
- Cylinder groups use `struct cg` (magic `0x090255`) with inode and fragment
  bitmaps, `cg_cs`/`frsum`, cluster summary/bitmap and a self-describing
  `nextfreeoff`; bits beyond `cg_ndblk` in a partial last group are marked
  used. `cg` descriptors fit in one block, so `fpg` is chosen automatically and
  larger volumes get multiple groups.
- Inodes: mode/uid/gid/nlink/size, atime/mtime/ctime, 12 direct blocks,
  single/double/triple indirect pointers, `di_blocks` (512-byte sectors,
  including indirect blocks), `di_flags`.
- Directories: `struct direct` entries (`d_ino`, `d_reclen`, `d_type`,
  `d_namlen`, name), 4-byte aligned, never crossing a 512-byte `DIRBLKSIZ`
  boundary; `.`/`..`; `nlink = 2 + subdirs`. Names up to 255 bytes.
- Symlinks: fast (target in `di_db`/`di_ib` area) while shorter than 60 bytes,
  otherwise data blocks. Character/block devices store `(major << 8) | minor`
  in `di_db[0]`; fifos and sockets use the usual inode fields.
- Volume size: `FsSize` / `fs-size`, otherwise content + slack; minimum
  32 MiB, maximum 2 GiB. Geometry is fixed at 8 KiB/1 KiB/128-byte inodes.

## Reading

- UFS1 superblock and cylinder groups, inodes, direct and indirect blocks,
  directories, fast and extent symlinks, devices, fifos/sockets, uid/gid/mode,
  root mode.
- Reads real `makefs -t ffs -o version=1` images (32/48/64/128 MiB with
  1–3 cylinder groups).
- UFS2 is recognized and rejected with a clear error.

## Options and usage

```yaml
schema: 1
format: ufs
size: 64M
options: { ufs.name: STOREUFS }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 64M
store rootfs.img ramfs ufs
```

## Verification

- `NyaFsTests/UfsTests.cs` — 22 cases: reading real `makefs` UFS1 images
  (32/48/64/128 MiB, 1–3 cylinder groups), round-trip, empty volume,
  minimum/auto size, 500 files over multiple groups, 60 MB multi-extent file
  (single + double indirect), 400-entry directory, uid/gid/mode, symlinks,
  devices/fifo, UFS2 rejection, rejects and the `store` pipeline.
- Oracle (SleuthKit in WSL; no `fsck` exists for UFS and no kernel module):
  - `fsstat -f ufs1` reports UFS 1, 8192/1024 and the expected 1/2/3 cylinder
    groups; `fls -f ufs1 -r -p` lists 342 entries with types
    `r/d/l/c/b/p/s`; `icat -f ufs1` reproduces every file (330/330 SHA-256 on
    32/64/128 MiB);
  - an independent Python checker (`check_ufs.py`, no NyaFs code) validates
    superblock/CG geometry, map offsets and sizes, inode/free bitmaps, CG and
    global summaries, `frsum`, cluster bitmaps/runs, metadata allocation, no
    double allocation, inode reachability, `di_blocks`, directory structure
    (512-byte blocks, `.`/`..`, dtype, link counts), indirect trees,
    devices/fifo/socket and SHA-256+size of every file — `RESULT: OK` on our
    32/64/128 MiB and 60 MB multi-extent images, the CLI `store` image and the
    auto-sized image; the same checker passes on real makefs reference images;
  - multi-extent evidence: a 60 MB file in a 128 MiB volume uses three runs
    across CG0/CG1 with single + double indirect blocks
    (`di_ib = [61512, 61520, 0]`, `di_blocks = 122960`) and `icat` matches;
  - `store out.img ramfs ufs` (including `set ramfs ufs.name STOREUFS`) gives
    a volume that `fsstat`/`fls`/`icat` and the checker accept.
- Fixtures: `NyaFsTests/Fixtures/ufs/ufs-{32,48,64,128}m.img.gz`.

## Limitations

- UFS2 is detected but not read or written.
- Fixed geometry (8 KiB blocks, 1 KiB fragments, 128-byte inodes); no
  `newfs`-style geometry options.
- No journal/soft updates, no snapshots, no sparse files, no hardlink identity
  (hardlinks become separate files), no xattrs/ACLs.
- Device `major` must fit 24 bits and `minor` 8 bits; labels are up to 32 bytes.
- There is no UFS `fsck`; validation relies on SleuthKit plus the independent
  checker (the kernel in WSL cannot mount UFS).
- Writer images must fit a `byte[]` (< 2 GiB).
