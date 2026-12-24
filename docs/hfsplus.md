# HFS+ / HFSX (Mac OS Extended)

HFS+ (signature `H+`) and its case-sensitive variant HFSX (signature `HX`) are
read and written (`fs.hfsplus`, aliases `hfs+`, `hfsplus`, `macos-extended`,
`hfsx`). HFS **classic** remains the separate `fs.hfs` plugin.

The writer builds a fresh "first clean snapshot"; it does not edit an existing
volume. The `case-sensitive` option selects HFSX instead of HFS+.

## Reading

- Volume header at offset 1024: block size, total/free blocks, fork
  descriptors (allocation, extents, catalog, attributes, startup),
  `nextCatalogID`, write count and `keyCompareType` (`0xCF` case folding or
  `0xBC` binary).
- Catalog B-tree: variable-length keys `(parentID, UTF-16BE name)` and folder /
  file / folder-thread / file-thread records. Lookup uses Apple's
  `FastUnicodeCompare` case-fold table (ported from `hfs-556.60.1`); HFSX uses
  binary comparison.
- Extents overflow B-tree: keys `(forkType, pad, fileID, startBlock)`; any fork
  with more than eight extents is read through it.
- Attributes B-tree: inline attributes (`kHFSPlusAttrInlineData`, `0x10`) are
  exposed as `FilesystemEntry.Xattrs` and, for the root, through `IRootXattrs`.
- BSD metadata: uid/gid, POSIX mode, timestamps; symlinks (target in the data
  fork), character/block devices (`special`, Darwin `dev_t`), fifos and sockets.
- Data and resource forks: data forks are read; resource forks and decmpfs
  compression are not decoded (compression xattrs remain visible as raw data).

### Journal replay

When the volume header has `kHFSVolumeJournaledBit` (`0x2000`) and a non-zero
`journalInfoBlock`, `HfsPlusReader` looks up the `JournalInfoBlock` (big-endian
flags, journal byte offset and size) at `journalInfoBlock * blockSize`. If the
journal is in the volume and initialized (`kJIJournalInFSMask`, no
`kJIJournalNeedInitMask`), the journal header (`JNLx`/`JHDR` magic, big- or
little-endian as determined by the magic byte order, checksum over the first
44 bytes) gives `start`/`end`/`size`/`blhdr_size`/`jhdr_size`. When
`start != end` the reader replays the circular transaction list into an image
copy:

- transactions are `block_list_header` chunks (`blhdr_size` bytes, big/little
  endian according to the journal header) followed by their data blocks;
- each chunk has `max_blocks`, `num_blocks`, `bytes_used`, flags and a checksum
  over the first 32 bytes; block_info entries carry target block number, block
  size, sequence/checksum; `BLHDR_CHECK_CHECKSUMS` verifies each block;
- data blocks wrap from the end of the journal to `jhdr_size`, killed entries
  (`bnum == -1`) are skipped, and the latest version of each target block wins
  (coalesced); `bytes_used` advances to the next transaction (wrapping past
  the header); replay stops at `start == end`;
- target block byte offset is `bnum * bsize`; the committed image is never
  modified.

`HfsPlusReader` exposes `JournalPresent`, `JournalDirty`, `JournalReplayed`,
`JournalReplayedBlocks`, `JournalError` and `IsComplete` (`IReadCompleteness`).
A bad magic/checksum/geometry sets `JournalError`, `IsComplete=false` and
falls back to the committed image.

## Writing

- 4096-byte allocation blocks and 4096-byte B-tree nodes.
- Primary volume header at 1024 and the alternate volume header at
  `totalBlocks * blockSize - 1024` (as `mkfs.hfsplus` writes it).
- Allocation bitmap file, catalog B-tree (folder/file/thread records), extents
  overflow B-tree and attributes B-tree; the startup file is empty.
- CNIDs start at 16, the root folder is 2. Dates use the 1904 HFS epoch.
  `kHFSVolumeUnmountedBit` is set; the volume is not journaled (HFSJ).
- Data forks are allocated as a single run when possible; tests can force
  fragmentation (`ExtentChunkBlocks`) so that more than eight extents produce
  extents-overflow records. Empty files are allowed.
- Entries: files, directories, symlinks (target stored in the data fork, no
  format limit beyond the volume size), character/block devices (major <= 255,
  minor <= 24 bits), fifos and sockets; uid/gid/mode are preserved.
- Names are stored as UTF-16BE in canonical decomposition (FormD) and ordered
  with `FastUnicodeCompare`. Duplicate names are rejected (case-insensitively
  on `H+`, exactly on `HX`).
- Inline xattrs only (value up to 3700 bytes, name up to 127 UTF-16 units);
  larger values are rejected.
- Volume name up to 255 UTF-16 units. Image size: `FsSize` / `fs-size`, else
  content + 1 MiB, minimum 32 MiB, maximum 2 GiB.

```yaml
schema: 1
format: hfsplus
size: 32M
options: { hfsplus.name: MacVolume, hfsplus.case-sensitive: false }
content: { dir: rootfs }
```

```text
load rootfs.tar
set ramfs size 32M
store rootfs.img ramfs hfsplus
```

## Verification

- `NyaFsTests/HfsPlusTests.cs` (11 tests): reading real `mkfs.hfsplus` H+ and
  HFSX fixtures, empty volume, round-trip, 300+ entry directory, 20 MB file
  with thousands of extents (extents overflow), HFSX case sensitivity, Unicode
  names/decomposition, the case-fold table vectors, inline xattrs (including
  near-node-size values in the oracle run), rejects and the plugin `store`
  pipeline.
- `NyaFsTests/HfsPlusJournalTests.cs` (4 tests): journal replay using
  `Fixtures/hfsplus/hfsplus-journal-base.img.gz` (32 MiB writer volume) and
  `hfsplus-journal-dirty.img.gz` (generated by
  `tools/make_hfsplus_journal_fixture.py`): in-FS journal (JIB block 4096,
  512 KiB at blocks 4097..4224), two wrapped big-endian transactions with
  block/header checksums updating `/hello.txt` to "HFS+ JOURNAL!" and
  `/other.txt` to "OTHER FILE!"; clean base and `mkfs.hfsplus` fixture,
  plugin import, corrupt block-list checksum -> `JournalError`,
  `IsComplete=false`, committed fallback. HFS+/HFSX group: **28/28**.
- Oracle in WSL (hfsprogs + SleuthKit; the kernel cannot mount HFS+ there):
  - `fsck.hfsplus -fn` clean on 32 MiB and 64 MiB images with 300+ entries,
    symlinks, char `1:3`, block `8:1`, fifo, socket, Cyrillic names and inline
    xattrs, and on the HFSX image and a CLI-built layout image;
  - `fls -f hfs -r -p` lists every entry with the right type;
  - `icat -f hfs` + SHA-256 matches the build manifest for all files
    (330/330 on the 32 MiB image, 323/323 on the 64 MiB image, 4/4 on HFSX);
  - a 20 MB file fragmented into 2560 runs (319 overflow records) is
    bit-exact through `icat`, proving the extents-overflow path.

## Limitations

- No resource forks (written empty), no decmpfs compression, no HFS wrapper,
  no ACL/security records. The writer emits a non-journaled volume; the reader
  replays an in-FS journal (v1 `JNLx`/`JHDR`), but external journals, journal
  relocation/history and journal-header writes are not handled.
- No hardlink identity: hardlinks become separate files.
- Fixed 4096-byte allocation blocks and 4096-byte B-tree nodes; the B-tree
  bitmap fits one header node (~30k nodes).
- Inline xattrs only (no fork-based attributes).
- Writer images must fit a `byte[]` (< 2 GiB).
- Device `special` is emitted as Darwin `dev_t` (`major << 24 | minor`), which
  is correct for macOS; Linux's `hfsplus` uses its own encoding for the same
  field, so device numbers shown there may differ. The reader accepts both.
- `.NET` FormD is used for canonical decomposition; a few compatibility
  characters (U+2000–2FFF, U+F900–FAFF) may differ from Apple's Unicode 3.2
  tables.
Manual reference generation and verification commands: [oracles.md](oracles.md).
