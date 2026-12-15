# Hardlink identity

Hardlinks are multiple directory names for one inode. The universal model
carries that identity so a `load` → `store` round-trip can recreate a single
inode instead of copying the file.

## Model

- `FilesystemEntry.InodeId` (`ulong?`) — on-disk inode number, `null` when the
  format/reader does not report one.
- `FilesystemEntry.LinkCount` (`uint`, default 1) — `nlink`; `0` means not
  reported, `1` a single name, `>1` a shared inode.
- `FilesystemItem.HardlinkId` (`ulong?`) — group id; `BaseFsReader` sets it to
  `InodeId` when `LinkCount > 1`. Directories are never grouped (their `nlink`
  includes subdirectories).
- `IFilesystemHardlinkBuilder.HardLink(Path, TargetPath, User, Group, Mode)` —
  a builder capability: create one more directory entry pointing at an existing
  inode, increment its link count, and do not allocate data/xattrs.
- `BaseFsWriter` keeps a `HardlinkId → first path` map per write:
  - the first name is written normally;
  - later names call `HardLink` when the builder implements the interface;
  - builders without the interface keep the previous behaviour (duplicate the
    file), so existing formats do not break.

The shared inode's metadata (uid/gid/mode, xattrs, timestamps, content) comes
from the **first** name; conflicting metadata on later names is ignored.

## Supported

| FS | Reader reports `InodeId`/`LinkCount` | Writer recreates hardlinks |
|---|---|---|
| ext2/ext3/ext4 | yes (`i_ino`, `i_links_count`) | yes (`Ext2FsBuilder.HardLink`, inode + nlink) |
| XFS | yes (`di_ino`, `di_nlink`) | yes (`XfsWriter.HardLink`, shared inode + `di_nlink`) |
| UFS1/UFS2 | yes (`Rec.Ino`, `di_nlink`) | yes (`UfsFsBuilder.HardLink`) |
| ReiserFS | yes (`dir_id/objectid`, stat-data nlink) | yes (`ReiserfsFsBuilder.HardLink`) |
| GFS2 | yes (dinode address, `di_nlink`) | yes (`Gfs2FsBuilder.HardLink`) |
| OCFS2 | yes (dinode block, `i_links_count`) | yes (`Ocfs2FsBuilder.HardLink`) |
| JFS | yes (`di_number`, `di_nlink`) | yes (`JfsFsBuilder.HardLink`) |
| Btrfs | yes (INODE_ITEM objectid, `nlink`) | yes (one INODE_ITEM, several INODE_REF/DIR_ITEM, one EXTENT_DATA set) |
| NTFS | yes (MFT record number, FILE_NAME count) | yes (several FILE_NAME + `$I30` entries, one record/data) |
| APFS | yes (inode id, `nchildren_or_nlink`) | yes (several drec + sibling records, one inode/data) |
| HFS+/HFSX | yes (inode CNID, `linkCount`) | yes (Apple indirect inode `iNode<CNID>`, `hlnk` link records, chain) |
| others | no (default `null`/1) | no — files are duplicated |

HFS+ hardlinks use Apple's indirect-inode scheme: a hidden `HFS+ Private Data`
folder (four U+0000 + name), `iNode<CNID>` inode files and `hlnk`/`hfs+` link
records with a first/prev/next chain and the `com.apple.system.hfs.firstlink`
xattr.

## Limits

- Regular files only; directories are rejected.
- Hardlinks cannot cross filesystems; the universal tree must keep both names
  in the same image.
- The writers do not verify that grouped names have identical content; the
  first name is authoritative.
- Builders are single-use; `HardLink` is idempotent for a repeated identical
  link on the same builder. UFS/OCFS2/GFS2 link counts are 16-bit (practical
  limit ~32k names).
- XFS `ContentSize()` still counts every hardlinked name, so an auto-sized
  image may be slightly larger than needed (explicit `FsSize` is unaffected).

## Manual checks (ext4/XFS)

```bash
e2fsck -fn out.ext4.img
debugfs -R 'stat /a.txt' out.ext4.img   # Inode: N, Links: 3
debugfs -R 'stat /b.txt' out.ext4.img   # same inode, Links: 3

xfs_repair -n out.xfs.img
xfs_db -r -c 'inode <ino>' -c 'p core.nlinkv2' out.xfs.img
```

Also see [`oracles.md`](oracles.md) for generating references and checking
content with external tools.

## Tests

`NyaFsTests/HardlinkTests.cs`:
- ext2/3/4 and XFS writers: 3 names (one nested) share `InodeId`, `LinkCount`
  is 3, a plain neighbour stays 1; content is stored once (free-block count is
  identical with/without an extra link name);
- shared xattrs/timestamps come from the first inode;
- a real ext4 image with nlink 3 is loaded, grouped and rebuilt (`e2fsck`
  clean, same inode/links);
- framework dispatch: builders with/without `IFilesystemHardlinkBuilder`
  (one `HardLink` call vs duplicate `File`);
- XFS directory hardlinks are rejected.
- Fixture: `NyaFsTests/Fixtures/ext/hardlink_ext4.img.gz`.
