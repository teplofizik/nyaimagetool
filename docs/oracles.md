# Oracles: generating and verifying filesystems manually

This page is a practical cheat sheet for building **reference images** and
**verifying** images produced by NyaImageTool. It complements the per-format
pages and the automated tests.

Environment: WSL Ubuntu (kernel 6.18). Windows paths are shown as
`F:\NYAFS\temp\...`, WSL paths as `/mnt/f/NYAFS/temp/...`. IMG is an image
file; TREE is a directory with the desired contents.

## Workflow

1. Generate a reference image with the vendor tool (or mount a fresh image and
   copy `TREE` into it when the tool can mount).
2. Run the structural checker (`fsck`/`repair`/`check`/`apfsck`).
3. Extract/read the content with an independent reader (mount, TSK,
   `debugfs`, `icat`, `UFS2Tool extract`, …) and compare SHA-256 with `TREE`.
4. Do the same on the NyaImageTool output (`store`, `build`, or `mkimage`) and
   compare both the fsck result and the extracted hashes.

Generic hash manifest:

```bash
cd TREE && find . -type f -print0 | sort -z | xargs -0 sha256sum > /tmp/hashes.txt
# after extraction to OUT (paths must correspond):
cd OUT && sha256sum -c /tmp/hashes.txt
```

NyaImageTool side:

```text
load input.img all <format>
inspect input.img
store output.img ramfs <format>
hash output.img
export output.img OUT
```

## Linux/desktop filesystems

| FS | Generate reference | Structural check | Content check |
|---|---|---|---|
| ext2/3/4 | `truncate -s 32M ref.img; mkfs.ext4 -F ref.img` (or `mkfs.ext2`/`mkfs.ext3`; modern: `-O metadata_csum,64bit`; inline: `-O inline_data,metadata_csum,64bit`) | `e2fsck -fn ref.img` | mount (`mount -o loop,ro`), `debugfs -R 'ls -l /'`, `debugfs -R 'stat /file'`, `dumpe2fs -h`; dirs: `debugfs -R 'htree /dir'`, `e2fsck -Dn` |
| XFS | `truncate -s 32M ref.img; mkfs.xfs -f ref.img` (sparse: `-i sparse=1`) | `xfs_repair -n ref.img`; `xfs_logprint -t ref.img` (`<CLEAN>`) | mount rw/ro; `xfs_db -r -c 'sb 0' -c 'p features_incompat' ref.img`; `xfs_io`/`setfattr`; `getfattr` or Python `os.listxattr`/`getxattr` |
| Btrfs | `truncate -s 64M ref.img; mkfs.btrfs -f ref.img` | `btrfs check --readonly ref.img` (and `--check-data-csum`) | mount; `btrfs inspect-internal dump-tree ref.img`; `btrfs subvolume list` |
| NTFS | `truncate -s 32M ref.img; mkfs.ntfs -F ref.img` | `ntfsfix -n ref.img` | mount (`ntfs-3g`), TSK `fls -f ntfs`/`icat -f ntfs`; symlinks: `ln -s`, `readlink`, `setxattr system.ntfs_reparse_data`, `ntfsinfo -F`; compressed: mount `-o compression`, `setxattr system.ntfs_attrib 0x800` |
| FAT12/16/32 | `mkfs.fat -F 32 ref.img` (or `mkfs.vfat`) | `fsck.fat -n ref.img` (`dosfstools`; also `fsck.vfat`) | mount, `mdir`/`mcopy` (`mtools`), TSK `fls -f fat` |
| exFAT | `mkfs.exfat ref.img` | `fsck.exfat -n ref.img` | mount (kernel exfat), TSK `fls -f exfat` |
| F2FS | `mkfs.f2fs -f ref.img` | `fsck.f2fs -f ref.img` | mount; `dump.f2fs -i <ino>` |
| EROFS | `mkfs.erofs ref.img TREE` (`erofs-utils`) | `fsck.erofs ref.img` | mount; `dump.erofs -S ref.img` |
| JFS | `mkfs.jfs -q ref.img` | `jfs_fsck -n ref.img` | mount; `jfs_tune -l` |
| UFS1/FFS | `makefs -t ffs -s 32m -o version=1 ref.img TREE` | no Linux fsck | TSK `fsstat -f ufs1`, `fls -f ufs1 -r -p`, `icat -f ufs1 img <ino>` |
| UFS2 | `UFS2Tool newfs -O 2 ref.img 32` (or `makefs -t ffs -o version=2`) | `UFS2Tool fsck_ufs -n ref.img` (fast-symlink/device false positives — see notes) | `UFS2Tool ls ref.img /`, `extract ref.img OUT /`, `stat` |
| ReiserFS 3.6 | built `mkreiserfs -f -q ref.img` (64 MiB minimum) | `reiserfsck --check -y -f ref.img` (“No corruptions found”) | `debugreiserfs -d ref.img`; no fsck-side content extraction |
| GFS2 | `truncate -s 128M ref.img; LOOP=$(losetup -f --show ref.img); mkfs.gfs2 -O -p lock_nolock -j 1 -t nya:test $LOOP; losetup -d $LOOP` | `fsck.gfs2 -n ref.img` | `gfs2_edit -p sb|rgs|root|... ref.img`; no file cat (independent checker) |
| OCFS2 | `mkfs.ocfs2 -F -b 4096 -C 4096 -N 1 -L NYAOCFS ref.img` (max-compat: `--fs-feature-level=max-compat --fs-features=nobackup-super`) | `fsck.ocfs2 -fn ref.img` (“All passes succeeded.”) | `debugfs.ocfs2 -R 'ls -l /' ref.img`, `-R 'cat <inode>' ref.img`, `-R 'stats'` |
| HFS classic | `hformat` (hfsutils) on a fresh image, or use a real reference; `hcopy` to populate | `fsck.hfs -fn ref.img` may reject our 512-byte B-tree (known); hformat + Python checker is the oracle | `hfsutils` (`hpmount`/`hpls`/`hpcopy` for HFS classic); TSK `fls -f hfs` (HFS+ only) |
| HFS+/HFSX | `mkfs.hfsplus -v LABEL ref.img`; populate via macOS or `hfsplus` tools | `fsck.hfsplus -fn ref.img` | TSK `fls -f hfs -r -p ref.img`, `icat -f hfs`; kernel `hfsplus` mount on a normal Linux host |
| APFS | `mkapfs -L LABEL ref.img` (apfsprogs) | `apfsck -cuw ref.img`; `apfs-label ref.img` | no mount in WSL; `apfs-fuse` on a host with FUSE, or independent Python checker |
| SquashFS | `mksquashfs TREE ref.sqfs -comp gzip` (or `xz`/`lz4`/`lzo`/`zstd`) | `unsquashfs -l ref.sqfs`; kernel mount | `unsquashfs -d OUT ref.sqfs`, compare hashes |
| CramFS | `mkfs.cramfs TREE ref.img` | `fsck.cramfs ref.img` / `cramfsck` | mount (`-t cramfs`) / `cramfsck -x OUT` |
| ROMFS | `genromfs -f ref.img -d TREE` | no fsck; kernel mount validates | mount `-t romfs` |
| UBIFS/UBI | `mkfs.ubifs -r TREE -m 2048 -e 126976 -c 1000 -o fs.ubifs`; `ubinize -o ref.ubi -m 2048 -p 128KiB ubinize.cfg` | `ubireader_extract_files -l ref.ubi -o OUT`; kernel UBI/UBIFS mount on MTD | `ubireader_extract_files`, compare hashes |
| JFFS2 | `mkfs.jffs2 -d TREE -o ref.jffs2` | `jffs2dump -c ref.jffs2` | kernel `mtdram`/`mtdblock` mount; independent parser |
| YAFFS2 | `mkyaffs2image TREE ref.yaffs2` | `unyaffs ref.yaffs2 OUT` | compare extracted hashes; kernel module on NAND |
| ISO9660 | `genisoimage -R -o ref.iso TREE` (or `xorriso`) | `isoinfo -d -i ref.iso`; `isoinfo -R -l -i ref.iso` | mount `-o loop,ro`; `isoinfo -R -x /file -i ref.iso` |
| UDF | `mkudffs ref.img`; `udflabel`; mount/copy | kernel `udf` mount validates; `udfinfo` | mount `-t udf`, compare hashes |

## Retro and educational formats

| FS | Generate | Verify / extract |
|---|---|---|
| CP/M | `cpmtools` (`mkfs.cpm -f trsg`), `cpmcp -f trsg` | `cpmls -f trsg`, `cpmcp -f trsg ref.img file 0:` |
| TRS-80 DMK/LDOS | real DMK samples, or `trs80-tool`/`trs80` Python tools | `trs80-tool info/check/dir/extract`, `disk add` |
| CoCo Disk BASIC | `cocofs format` (cocofs tools) | `cocofs ls/copyout/copyin` |
| RT-11 | real RT-11 RL02 kit (SIMH `rtv53swre.tar.Z`) | independent Python checker; `rt11fs` reference |
| UNIX V6 | real `ra1boot.rx50` / `v6` tools | independent Python checker (bmap/free list) |
| MFS | real 400K MFS image or `mfs` tools | independent Python checker (MDB/VABM) |
| xv6 | build `mkfs/mkfs.c` (MinGW/Linux) | `mkfs` reference + independent Python checker |
| easy-fs / ucore SFS / OS-161 SFS | own builders only (no host mkfs) | independent Python checkers in `F:\NYAFS\temp\{efs,sfs,sfs161}` |
| Apple II DOS 3.3 | `mkdos33fs` + `dos33` (dos33fsprogs) | `dos33 CATALOG/LOAD` |
| Commodore D64/D71/D81 | `cc1541` | `cc1541 -X` (list/extract), `c1541` |
| Acorn DFS | `beebtools.dfs` (Python) | `beebtools.dfs` list/extract |
| OS-9 RBF | ToolShed `os9 format/copy` | `os9 dcheck/dir/copy` |
| TR-DOS | real `.trd` samples, `zx-files` reference | independent Python checker; `trdos` tools |
| ANDOS/MicroDOS/NORD | real BK images, `bkdecmd` reference | `bkdecmd`, independent Python checker |
| Amiga ADF | `adf`/`xdftool` (amitools) | `xdftool`/`adf` extract |
| Atari DOS | `atari` tools / real ATR | `atari` extract; independent checker |
| ProDOS | `mkprodos` / AppleCommander | `AppleCommander -l/-x` |
| HFS classic | `hformat` (hfsutils) | `hfsutils`, TSK (HFS+ only) |
| MFS/educational | see above | custom Python checkers |

## Content readers (independent of NyaFs)

- **Sleuth Kit** (`tsk`): `fsstat -f <type>`, `fls -r -p`, `icat`, `istat` —
  ext, FAT, NTFS, HFS/HFS+, UFS1/2, ISO9660, YAFFS2, etc.
- **ext**: `debugfs -R 'ls -l /'`, `-R 'stat /file'`, `-R 'cat /file'`.
- **XFS**: `xfs_db`, `xfs_io`, `xfs_repair`; mount when possible.
- **Btrfs**: `btrfs inspect-internal dump-tree`, `btrfs subvolume list`,
  `btrfs check --check-data-csum`.
- **OCFS2**: `debugfs.ocfs2 -R 'ls -l /'`/`'cat <inode>'`/`'stats'`.
- **GFS2**: `gfs2_edit -p sb|rgs|rg N|rgbitmaps|root|...`.
- **ReiserFS**: `debugreiserfs -d`/`-p`/`-1 block`.
- **UFS**: Sleuth Kit (`fls -f ufs1/ufs2`), UFS2Tool (`ls`/`extract`/`stat`).
- **APFS**: `apfsck`, `apfs-label`; `apfs-fuse` only on a host with working
  FUSE.
- **SquashFS**: `unsquashfs -l/-d`.
- **CramFS/ROMFS/ISO/UDF**: kernel mounts or format-specific dump tools.

## Known caveats

- **UFS2Tool `fsck_ufs`** does not special-case FreeBSD fast symlinks or device
  `di_db[0]`; it may report false `OUT OF RANGE`/`DUP` for those. Use
  `ls`/`stat` and reader round-trip for such nodes.
- **HFS classic** `fsck.hfs` (hfsprogs) can reject the writer's 512-byte
  B-tree (“Invalid B-tree node size”); use `hformat`-generated references and
  the independent Python checker.
- **APFS** volume labels are required by `apfsck`; pass a label when building
  a reference or an image for manual checks. APFS `apfsck` limits the number
  of volumes by container size (3 volumes need >512 MiB).
- **ReiserFS** needs 64 MiB minimum with the default 8193-block journal; 32 MiB
  images need a smaller `-s` journal.
- **GFS2/OCFS2** need a loop device for `mkfs`; their `fsck` tools work offline
  on the image.
- **ext4 writer** (1.26.0+) emits the mke2fs default profile: 256-byte
  inodes, `metadata_csum`, `64bit`, `flex_bg`, `sparse_super`,
  `resize_inode` (inode 7 + reserved GDT blocks), `orphan_file` (inode 12),
  `large_file`/`huge_file`/`dir_nlink`, `signed_directory_hash`; ext2/ext3
  keep 128-byte inodes and no csum. `dir_index` (1.26.1) writes real htree:
  directories that fit one block stay linear, larger ones get a
  `dx_root`/`dx_node`/leaf tree (HALF_MD4, ≤2 levels, `dx_tail` checksum);
  `e2fsck -D` may rebalance leaves (exit 1 = modified, then clean).
  `dumpe2fs -g` matches `mke2fs`'s group layout at the tested sizes.
- **ext4 names** are UTF-8 with a 255-**byte** limit; a 1.23.0 fix stopped
  truncating names whose byte length exceeds their character count.
- **ext4 device nodes** use the kernel `old_encode_dev` encoding
  (`(major << 8) | minor`, major ≤ 0xFFF, minor ≤ 0xFF); fixed in 1.23.1
  (earlier writers stored 0:0 and the reader swapped the fields). Verify
  with `debugfs -R 'stat /dev/null'` or `stat -c '%t:%T'` after a ro mount.
- **NTFS reparse**: the writer defaults to `ntfs.symlink-tag=lx`
  (`IO_REPARSE_TAG_LX_SYMLINK`, exact under ntfs-3g/WSL, opaque to
  Windows); `windows` uses `\??\C:\...` substitute names and is
  resolved to a mount path by ntfs-3g. Directory reparse points are read
  as directories but load→store degrades them to empty directories.
  `$Extend\$Reparse` index entries are not created; `ntfsfix -n` is clean.
- **NTFS compression**: ntfs-3g can create compressed files — mount
  `ntfs-3g -o loop,compression` and mark a directory with
  `setxattr system.ntfs_attrib = 0x800` (u32 LE) before writing files;
  `ntfsinfo -F` reports `Compression unit: 4`. The reader decodes LZNT1
  (raw units, compressed units, sparse tails); the writer stays dense.
- **XFS xattrs** use shortform, leaf/leafn/node and remote value blocks
  (≤64 KiB), but no attribute btree (`di_aformat=3`); the attr extent map
  must fit the inode, so extreme fragmentation is rejected. `getfattr` may
  be missing in WSL — use Python `os.listxattr`/`os.getxattr`.
- **XFS `sparse`** is opt-in (`xfs.sparse true`); the writer emits dense
  64-inode chunks, the reader decodes kernel `holemask` records.
- **ext4 `inline_data`** is written only with `ext4.inline-data true`;
  capacity is 128 bytes (60 `i_block` + 68 `system.data`). Real images can
  use inode-body xattrs; the reader handles both.
- **FAT/exFAT** timestamps are local DOS wall-clock with 2-second resolution.
- **SquashFS 1/2/3 writers** still use build time for timestamps (4.0 preserves
  supplied times).
- **Hardlinks**: readers expose `FilesystemEntry.InodeId`/`LinkCount`;
  ext2/3/4, XFS, UFS1/2, ReiserFS, GFS2, OCFS2, JFS, Btrfs, NTFS, APFS and
  HFS+ recreate hardlinks; other/retro writers currently duplicate the file
  (see [`hardlinks.md`](hardlinks.md)).
