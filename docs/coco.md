# Tandy CoCo Disk BASIC / .dsk (external plugin, read/write)

`NyaFsAncientFs` reads and writes raw Tandy Color Computer Disk BASIC (DECB)
images:

```text
load "Robert Rhythm_SS.35T.18S.dsk"
ls /
export out/
```

## Reader support

- 35- or 40-track raw images, 18 sectors of 256 bytes;
- directory track 17, directory sectors 3-11, 32-byte entries;
- granule map in sector 2 as a next-granule chain;
- 9-sector granules, directory track skipped in the chain;
- last-sector byte count stored big-endian in the directory entry;
- BASIC / data / machine-code / text file types, flat namespace.

## Writer

`CocoDosWriter` builds a fresh image:

- `set ramfs cocodos.tracks 35|40` — geometry for new images; the size is
  otherwise taken from `FsSize` (`161280` = 35 tracks, `184320` = 40 tracks);
- the image is initialised to `0xFF` (free granules/free directory slots, like
  `cocofs format`);
- granules are allocated from granule 0 upward, chained in the granule map
  (last granule `0xC0 | sectors`), directory entries live in track 17 sectors
  3-11 (72 slots);
- file type/encoding follows the extension: `.BAS` -> Basic/Binary,
  `.BIN` -> Code/Binary, `.DAT` -> Data/Binary, `.TXT` -> Text/ASCII,
  `.ASM`/`.C`/`.H` -> Data/ASCII, anything else -> Data/Binary;
- the last-sector byte count is the number of bytes used in the final sector
  (1-256); the tail of the last granule is zeroed;
- limits: 72 entries, no subdirectories and **no zero-length files** (DECB has
  no representation for them); no boot code is generated, so the disk is
  readable but not bootable.

## Limitations

- only raw `.dsk` images; DMK/IMD are handled by their container readers;
- no os9/FLEX filesystems and no subdirectories;
- ASCII/binary encoding is exposed only as file content.

## Usage

```text
load "Robert Rhythm_SS.35T.18S.dsk"
ls /
export out/

build  layout.yaml fresh.dsk
store  fresh.dsk ramfs cocodos
```

## Verification

- real `Robert Rhythm_SS.35T.18S.dsk` from Disk-Archive;
- names/sizes/hashes cross-checked with `cocofs` (`MENU.BAS`, `GFX.BIN`);
- images written by `CocoDosWriter` are listed/extracted by `cocofs`
  (`ls`/`copyout`) with matching content, and `cocofs copyin` successfully
  adds a `.BIN` file to a written image;
- an independent granule-map/directory/content checker covers 35/40 tracks,
  72 entries, 73 rejection, capacity limits and empty-file rejection;
- the real `sample0.dsk` rebuild preserves all 12 files and their content;
- `CocoDosTests` covers 12 files, sizes, SHA-256, pipeline loading and the
  writer.
