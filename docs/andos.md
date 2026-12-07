# ANDOS (Elektronika BK-0010/0011)

ANDOS is a disk operating system for the Soviet Elektronika BK-0010/BK-0011
home computers. Its volume is a standard **FAT12** disk (IBM PC can read it)
with BK-specific directory fields and a PDP-11 boot sector.

- Plugin: `fs.andos` (aliases `ao-dos`, `bk-andos`, `bk0010`, `bk-0010`),
  **read-only**.
- Code: `Plugins/NyaFsAncientFs/Andos{Reader,FilesystemPlugin}.cs`.
- References: <https://github.com/prcoder-1/digger-bk0010>
  (`ANDOS.IMG`, `mkandos.py`) and the BK documentation chapter 22
  (`prcoder-1/bk0010-01-docs`).

## Layout

800 KiB disk: 80 tracks x 2 sides x 10 sectors x 512 bytes.

```text
block 0       PDP-11 boot code + MS-DOS BPB (OEM "ANDOS", media 0xF9)
blocks 1-2    FAT copy 1
blocks 3-4    FAT copy 2
blocks 5-11   root directory: 112 entries x 32 bytes
blocks 12+    data; cluster N (N >= 2) occupies blocks (N+1)*4 .. (N+1)*4+3
```

The BPB is the standard FAT12 BPB at offset 11: 512 bytes/sector,
4 sectors/cluster, 1 reserved sector, 2 FATs, 112 root entries, 1600 sectors,
media `F9`, 2 sectors/FAT. FAT12 entries are 12 bits (`FFF` = end, `0` = free).

Directory entry (32 bytes):

```text
0   name[8]
8   extension[3]
11  attribute (0x10 subdirectory, 0x08 volume label, 0x01 read-only)
12  reserved[8]
20  subdirectory number (for a subdirectory marker)
21  parent subdirectory number (0 = root)
22  BK load address
24  MS-DOS date
26  first cluster
28  length (u32, little-endian)
```

The first byte `0xE5` marks a deleted entry, `0x00` ends the directory.

ANDOS 3.x keeps one flat root directory. A subdirectory is a marker entry
with attribute `0x10` and a **zero first cluster**; byte 20 is its number and
byte 21 is its parent number. Files point to their parent number in byte 21,
so the tree is reconstructed from numbers rather than from FAT subdirectory
clusters.

## Usage

```text
inspect F:\TEMP\Images\public\ancient\andos-multi.img
load    F:\TEMP\Images\public\ancient\andos-multi.img
ls
export  F:\TEMP\out\andos
```

## Samples

- `NyaFsTests/Fixtures/andos/andos-800k.img` — generated with the reference
  `mkandos.py` from the real `ANDOS.IMG`: `ANDOS.SYS` (47,104 bytes),
  `HELLO` (12), `DATA` (3000), `TEXT` (16).
- `public/ancient/andos-800k.img` — the real 800 KiB `ANDOS.IMG`
  (`ANDOS.SYS` only).
- `public/ancient/andos-multi.img` — the generated multi-file image.
- Tests: `NyaFsTests/AndosTests.cs`.
