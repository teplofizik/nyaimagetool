# MFS (Macintosh File System, 1984)

MFS is the flat filesystem of the first Macintosh. It is read and written
(`fs.mfs`, aliases `mfs1`, `macintosh`). MFS has no folders on disk: the Finder
folders are metadata, so the writer accepts only root files.

## On-disk layout

- 512-byte sectors. The Master Directory Block is in block 2 (offset 1024),
  64 bytes:
  - signature `0xD2D7`, creation/modification dates, attributes, file count,
    directory start block and count, allocation block count and size, clump
    size, allocation start block, next CNID, free block count and the volume
    name (Pascal string, 28 bytes).
- The Volume Allocation Block Map (VABM) starts at `MDB + 64` and holds
  12 bits per allocation block, 3 bytes per two blocks, high nibble first. It
  may span several sectors.
- Allocation blocks are numbered from 2; allocation block N lives at
  `drAlBlSt * 512 + (N - 2) * drAlBlkSiz`.
- The VABM doubles as the file block chain: an entry holds the next allocation
  block of the same file, `1` marks the last block and `0` means free.
- The directory occupies `drDirCnt` blocks from `drDirSt`. Each record is 51
  fixed bytes followed by the name and padded to an even size:
  attributes at 0 (`0x80` = record in use, bit 0 = read-only), CNID at 18,
  first allocation block at 22, logical length at 24, name length at 50 and
  the name from 51. The reader stops a block at the first record without the
  in-use bit.

## Writing

- Flat namespace: only regular files at the root. MFS has no directories,
  symlinks, device nodes, permissions or resource forks in this model.
- Names are at most 255 bytes and a record must fit in one 512-byte directory
  block. Names are stored as the UTF-8 bytes of the universal filename; the
  reader decodes bytes as Latin-1, so non-ASCII names come back as Latin-1.
- Allocation block size starts at 512 bytes and doubles until the volume has at
  most 4094 allocation blocks (the VABM value is 12 bits), so a 400 KiB floppy
  uses 512-byte blocks and larger volumes use larger blocks.
- File data is allocated sequentially and chained through the VABM; the last
  block points to 1, free blocks stay 0. The volume name option `mfs.name`
  accepts up to 27 bytes (default `NYAMFS`), the image size comes from
  `Fs.FsSize` (`fs-size`) or the content plus one MiB of slack.

```yaml
schema: 1
format: mfs
size: 400K
options: { fs-size: 400K, name: "MFS TEST" }
content: { dir: rootfs }
```

```text
load disk.mfs
set ramfs mfs.name NEWVOL
store fresh.mfs ramfs mfs
```

## Verification

- `MfsTests` reads the committed `mfs_sample.img.gz` fixture (400 KiB, three
  files, created by an MFS formatter) and rebuilds it from its own flat tree:
  names, sizes and contents compare equal.
- Round-trip tests cover an empty file, a read-only file (mode 0444 via the
  record attribute), a 40000-byte file and a 255-character name.
- An independent Python checker ran on a CLI-built 400 KiB image and on the
  rebuilt fixture: MDB geometry (`drDirSt + drDirCnt == drAlBlSt`), 12-bit VABM
  decoding, per-file block chains without block reuse, the last block pointing
  to 1, all other blocks free (0), `drFreeBks`, directory records (unique
  names/CNIDs, name lengths) and SHA-256 of every file against the source
  directory.

## Limitations

- Flat namespace only; resource forks, Finder metadata and MacRoman names are
  not written.
- At most 4094 allocation blocks; the writer raises the allocation block size
  for larger volumes.
- The directory is limited to the records that fit in the reserved directory
  blocks (all records must fit one 512-byte block each).
