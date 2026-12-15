# UFS1 / UFS2 / FFS

UFS1 (the BSD Fast File System layout) is read and written (`fs.ufs`, aliases
`ufs1`, `ffs`, `freebsd-ufs`). UFS2 is read and written by the separate
`fs.ufs2` plugin (`ufs2`, `ufs-2`, `ffs2`, `freebsd-ufs2`).

## UFS1 layout (writer)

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

## UFS2 layout (writer)

- Superblock at offset **65536** (`SBLOCK_UFS2`, magic `0x19540119`), copied in
  every cylinder group.
- **256-byte** `ufs2_dinode` inodes with 64-bit `di_db[12]`/`di_ib[3]`, 64-bit
  size/blocks and 64-bit timestamps (including `di_birthtime`), `di_flags`,
  `di_extsize`/`di_extb` (unused). Cylinder groups, bitmaps, summaries and
  directory entries are the same layout as UFS1 (`struct direct` keeps the
  8-byte header with a 32-bit inode).
- Fast symlinks are inline while shorter than `fs_maxsymlinklen` (120 bytes for
  UFS2); longer targets use data blocks. Devices store `(major << 8) | minor`
  in `di_db[0]`; fifos/sockets as usual.
- Writer geometry: 8 KiB blocks / 1 KiB fragments, direct + single/double/triple
  indirect, multiple cylinder groups for larger volumes, 32 MiB–2 GiB.
- The reader accepts any UFS2 block/fragment geometry with 256-byte inodes
  (verified on a 32 KiB/4 KiB `makefs` image).

## Reading

- UFS1 superblock and cylinder groups, inodes, direct and indirect blocks,
  directories, fast and extent symlinks, devices, fifos/sockets, uid/gid/mode,
  root mode.
- Reads real `makefs -t ffs -o version=1` images (32/48/64/128 MiB with 1–3
  cylinder groups).
- UFS2 detection (`0x19540119` at 65536), 256-byte inodes, 64-bit pointers and
  timestamps; reads real `UFS2Tool makefs -o version=2` images.

## Options and usage

```yaml
schema: 1
format: ufs
size: 64M
options: { ufs.name: STOREUFS }
content: { dir: rootfs }
```

```yaml
schema: 1
format: ufs2
size: 64M
options: { ufs2.name: STOREUFS2 }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 64M
store rootfs.img ramfs ufs      # UFS1
store rootfs.img ramfs ufs2     # UFS2
```

## Verification

- `NyaFsTests/UfsTests.cs` (UFS1) — 22 cases: reading real `makefs` UFS1 images
  (32/48/64/128 MiB, 1–3 cylinder groups), round-trip, empty volume,
  minimum/auto size, 500 files over multiple groups, 60 MB multi-extent file
  (single + double indirect), 400-entry directory, uid/gid/mode, symlinks,
  devices/fifo, rejects and the `store` pipeline.
- `NyaFsTests/Ufs2Tests.cs` — 20 cases: reading a real `UFS2Tool makefs`
  UFS2 fixture, empty volume, round-trip, 300/400-entry directories, 500 files,
  60 MB multi-extent file, symlinks (including 120-byte inline), devices,
  fifo/socket, `store ... ufs2`.
- UFS1 oracle (SleuthKit in WSL; no `fsck` for UFS and no kernel module):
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
    (`di_ib = [61512, 61520, 0]`, `di_blocks = 122960`) and `icat` matches.
- UFS2 oracle (`UFS2Tool` in Windows; it runs on .NET 8 and has a real
  `fsck_ufs`):
  - `UFS2Tool fsck_ufs -n` is clean on writer images: `tree32` (313 files),
    `tree64`, `files128` (502 files), `huge128` (60 MB file), `many400`
    (400 files, 402 entries), `empty32`, and a `load`+`store` round-trip image;
  - `UFS2Tool ls` lists the tree (files, dirs, links, devices, fifo, socket)
    and `extract` + SHA-256 reproduces every file: 308/308 on `tree32` and
    `tree64`, 60 MB + 2 MB files on `huge128`, 400/400 on `many400`;
  - `UFS2Tool stat` confirms uid/gid/mode and special-file types.
  - Note: this `fsck_ufs` reimplementation does not special-case FreeBSD's
    inline (fast) symlinks or device `di_db[0]` rdev, so it reports false
    `OUT OF RANGE`/`DUP` for images containing those. The on-disk layout is the
    correct FreeBSD one; those entries are verified with `ls`/`stat`, the C#
    reader round-trip and the FreeBSD layout rules.
- Fixtures: `NyaFsTests/Fixtures/ufs/ufs-{32,48,64,128}m.img.gz` (UFS1),
  `NyaFsTests/Fixtures/ufs2/ufs2-64m.img.gz` (UFS2, built by UFS2Tool).

## Limitations

- Writer geometry is fixed at 8 KiB blocks / 1 KiB fragments (UFS1 and UFS2);
  no `newfs`-style geometry options. The UFS2 reader accepts other geometries.
- No journal/soft updates, no snapshots, no sparse files, no hardlink identity
  (hardlinks become separate files), no xattrs/ACLs.
- Device `major` must fit 24 bits and `minor` 8 bits; labels are up to 32 bytes.
- UFS1 has no `fsck`; validation relies on SleuthKit plus the independent
  checker. UFS2 uses `UFS2Tool fsck_ufs` (with the fast-symlink/device caveat
  above).
- Writer images must fit a `byte[]` (< 2 GiB); one file is limited to 1 GiB in
  the UFS2 writer.
Manual reference generation and verification commands: [oracles.md](oracles.md).
