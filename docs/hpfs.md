# OS/2 HPFS (`fs.hpfs`, read/write)

HPFS (High Performance File System) is the 32-bit filesystem introduced
with OS/2 1.2. It uses 512-byte sectors, allocation bitmaps per 8 MiB band,
FNODE/ALSEC allocation B+trees, 4-sector DNODEs for directory B-trees and
extended attributes (EAs) for POSIX-style metadata and symlinks.

- Plugin: `fs.hpfs` (aliases `hpfs`, `os2-hpfs`, `os2hpfs`, `ibm-hpfs`, `hpfs2`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/HpfsFormat.cs`, `HpfsReader.cs`,
  `HpfsWriter.cs`, `HpfsFilesystemPlugin.cs`.
- Extension: `hpfs` (detection is content-based: superblock/spareblock
  signatures at sectors 16/17 and a valid version/size/root).
- Sector size: 512 bytes (fixed).

## Layout

- Sector 0: HPFS boot sector / BPB (`HPFS    ` @0x36, signature `28` @0x26,
  `55 AA` @0x1FE). Sectors 1..15 are boot code (zeroed by the writer).
- Sector 16: superblock: magic `0xF995E849` / `0xFA53E9C5`, version 2
  (functional version 2 for <= 4 GiB), root FNODE LBA @0x0C, sector count
  @0x10, bad block count @0x14, bitmap directory LBA @0x18, bad block list
  LBA @0x20, directory band (start @0x34, count @0x30, inclusive end @0x38,
  bitmap @0x3C) and user-ID table LBA @0x60.
- Sector 17: spare block: magic `0xF9911849` / `0xFA5229C5`, status byte @8
  (`0x20` fast-formatted/clean, dirty bit 0), hotfix map LBA @0x0C, used/total
  hotfix counts @0x10/@0x14, spare DNODE counts @0x18/@0x1C, code page
  directory LBA @0x20, code page count @0x24, superblock CRC @0x28 and
  spareblock CRC @0x2C, spare DNODE list at 0x6C (20 entries in writer).
- Allocation bitmaps: one 4-sector (2048-byte) bitmap per 8 MiB band,
  16384 bits, LSB-first; bit **1 = free**, 0 = allocated. The superblock
  bitmap LBA points to a table of band bitmap LBAs (4 sectors per 512 bands).
  Band 0's bitmap is placed after the table; other bands use the start of even
  bands and the last 4 sectors of odd bands. Bits past the volume end are 0.
- Directory band: preallocated 4-sector-aligned sectors with a separate
  4-sector bitmap, one bit per 4-sector DNODE (1 = free, 0 = used). The band
  is marked allocated in the main bitmaps.
- Bad block list (4 sectors, first word = next list or 0), hotfix map
  (4 sectors, `from[]` then `to[]`), preallocated hotfix sectors, code page
  info/data sectors, user-ID table (8 sectors).
- FNODE: one 512-byte sector per file/directory. Magic `0xF7E40AAE` @0;
  name length @0x0C and first 15 name bytes @0x0D; parent directory FNODE
  LBA @0x1C; ACL fields @0x20..0x2B; EA fields (`ea_size_l` @0x2C,
  `ea_secno` @0x30, `ea_size_s` @0x34); flags u16 @0x36 (bit 1 = EA sectors
  are mapped by an anode/ALSEC, bit 8 = directory); B+tree header @0x38;
  eight 12-byte extent leaves or twelve 8-byte internal pointers @0x40;
  file length @0xA0; number of needed EAs @0xA4; inline EA offset @0xB8
  (`0xC4`); inline EA area @0xC4..0x1FF (316 bytes).
- ALSEC: one sector, magic `0x37E40AAE`, self @4, parent @8, B+tree header
  @0x0C (40 leaf extents or 60 internal pointers from @0x14). Used by the
  reader to read fragmented files and anode-mapped EAs.
- DNODE/DIRBLK: 4 consecutive sectors (2048 bytes), 4-sector aligned.
  Magic `0x77E40AAE` @0; `first_free` @4; change/top bit @8 (bit 0 set only
  for a directory's root DNODE); parent pointer @0x0C (directory FNODE for
  the root DNODE, otherwise parent DNODE); self pointer @0x10; sorted
  directory entries from @0x14.

## Directory B+tree

Every directory has one B+tree in its DNODE tree:

- Each entry is `size` u16 @0, flags @2 (`0x01` special `..`, `0x04` B-tree
  down pointer, `0x08` dummy end), DOS attributes @3 (`0x01` read-only,
  `0x02` hidden, `0x10` directory, `0x20` archive, `0x40` non-8.3),
  FNODE LBA @4, write/read/creation Unix timestamps @8/@0x10/@0x14, file
  size @0x0C, EA size @0x18, ACL count @0x1C, code page @0x1D, name length
  @0x1E, name @0x1F, padded to a 4-byte size; a down pointer (if present) is
  the last 4 bytes. The dummy end entry (`FF`, flags `0x08`) terminates each
  DNODE and may carry a down pointer to the rightmost child.
- The first logical entry is the special `01 01` entry (flags `0x01`,
  attributes directory, FNODE = directory's own FNODE); it supplies the
  directory timestamps and is not exposed as a name.
- Names are compared case-insensitively using the volume upcase table. The
  writer uses ASCII uppercasing and an identity high-byte table (the same
  table written into the volume's CP437 code page data), matching the
  stored code page.
- Reading is in-order: for every entry with a down pointer the child DNODE is
  visited before emitting the entry. Internal-node entries are real directory
  entries; leaves contain the rest.
- The writer builds a balanced static tree from the sorted entry list. Leaf
  and internal capacities are derived from the largest entry in each
  directory, so any number of entries (multi-level trees included) fits
  without incremental splits.

## Extended attributes (EAs)

EA list entries are `flags u8`, `name_len u8`, `value_len u16`, name bytes,
NUL, then value bytes. `flags & 1` means an indirect value of 8 bytes
(`real_len u32`, sector u32); `flags & 2` marks the sector as an ALSEC root.
The list is either inline in the FNODE (`ea_size_s`, starting at
`ea_offs + acl_size_s`) or in a contiguous sector run / ALSEC tree
(`ea_size_l`, `ea_secno`).

The reader/writer map the Linux HPFS conventions:

| EA | Size | Meaning |
|---|---|---|
| `UID` | 2 | owner user ID (u16 LE) |
| `GID` | 2 | owner group ID (u16 LE) |
| `MODE` | 2 | full POSIX mode: type bits (`S_IFMT`) + permission bits |
| `DEV` | 4 | `new_encode_dev(major, minor)` for char/block nodes |
| `SYMLINK` | variable | link target bytes; symlink mode is `0777` |

Without a `MODE` EA the reader uses `0755` for directories and `0644` for
files, clearing write bits when the directory entry is read-only. Without
`UID`/`GID` the owner is `0:0`. Extra (non-special) EAs are exposed through
`FilesystemEntry.Xattrs` and written back by the writer. The writer always
writes explicit `UID`, `GID` and `MODE` EAs (and `DEV`/`SYMLINK` as needed);
EA lists larger than 316 bytes are stored in an external contiguous run.

Names and symlink targets are stored as bytes. The reader accepts ASCII,
strict UTF-8 (for example Cyrillic UTF-8 names) and falls back to CP437 for
OEM bytes; the writer uses CP437 when every character is representable and
UTF-8 otherwise. HPFS-forbidden filename characters (`< 0x20`, `" * / : < >
? \ |`, trailing `.`/space) and names longer than 254 bytes are rejected.

## Writer

Options (`set ramfs hpfs.<name> <value>`):

- `hpfs.label` — volume label, up to 11 ASCII characters (default `NYAHPFS`),
  written to the boot sector and padded with spaces in the superblock.
- `hpfs.blocks` — volume size in 512-byte sectors when `FsSize` is not set.
  The default is 32768 sectors (16 MiB); without an explicit option the
  writer grows the volume in 8 MiB steps until the tree fits. `FsSize`
  takes precedence. Sizes are padded up to a multiple of 4 sectors (2 KiB).

The writer creates a fresh clean v2 volume: boot sector, superblock,
spareblock with valid HPFS386-style checksums, allocation bitmaps with
padding bits cleared, hotfix map/spares, a minimal CP437 code page pair,
directory band, spare DIRBLKs, FNODEs, EA runs, balanced directory DNODE
trees, contiguous file data and extended EA lists. Every generated image
was checked with `fst 0.5b` (`check -s -p`) — 0 errors (only the expected
`COUNTRY.SYS not found` warning on Linux).

Limits: files are written as one contiguous extent (the reader supports
multi-extent/ALSEC trees); each directory's DNODE tree must fit the
directory band (up to 4096 DNODEs, ~32 MiB band limit); image is limited by
`byte[]`/`Int32.MaxValue`; EA values are limited to 65535 bytes; hard links
are written as duplicate files (HPFS has no native hardlink identity);
ACLs, HPFS386/LAN Server checksums beyond the compatibility fields, and
multimedia (functional version 4) layout are not implemented. The writer
does not generate OS/2 boot code, and partition-table MBR detection is
handled by the generic disk plugin.

## Verification

- Fixture `NyaFsTests/Fixtures/hpfs/hpfsutils-sample.img.gz` (32 MiB,
  compressed from an image formatted/populated with `hpfsutils`
  `mkhpfs` + `hpfsimg`): root files, nested `sub/deep.txt`, empty file and
  directory, long filename and a 200000-byte pattern file.
- `NyaFsTests/HpfsTests.cs` (7 tests): reads the hpfsutils fixture and
  imports it, writer round-trip with UID/GID/mode/timestamps, xattrs,
  long external-EA symlink, char/block devices, FIFO/socket, nested dirs,
  CP437/UTF-8 names; multi-level directory B+tree (400 root files + 170
  long names in a subdirectory); auto-size and `hpfs.blocks` 4 MiB volume;
  fragmented file via an FNODE -> ALSEC tree; invalid-input rejection.
- Independent oracles: `hpfsutils/inspect` (boot/super/spare/code page
  parsing) and the full `fst 0.5b` checker built from
  `https://github.com/nepx/hpfsutils` (`fst/` source): writer images
  (16 MiB full tree, 16 MiB 570-file multi-level directory, 4 MiB option)
  report `total errors: 0`; the long symlink EA size and external EA run
  are accepted.

References: Linux `fs/hpfs` (`hpfs.h`, `map.c`, `anode.c`, `inode.c`,
`dnode.c`, `ea.c`, `name.c`, `alloc.c`), `hpfsutils`
(`mkhpfs.c`, `hpfsimg.c`, `inspect.c`, `fst/`), and the OS/2 HPFS
format description linked from `hpfsutils`.
