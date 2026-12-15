# ANDOS (Elektronika BK-0010/0011)

ANDOS is a disk operating system for the Soviet Elektronika BK-0010/BK-0011
home computers. Its volume is a standard **FAT12** disk (IBM PC can read it)
with BK-specific directory fields and a PDP-11 boot sector.

- Plugin: `fs.andos` (aliases `ao-dos`, `bk-andos`, `bk0010`, `bk-0010`),
  **read/write**.
- Code: `Plugins/NyaFsAncientFs/Andos{Reader,Writer,FilesystemPlugin}.cs`.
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

## Writer

`AndosWriter` builds a fresh 800 KiB volume:

- `set ramfs andos.label "VOLUME"` — 11-character boot-sector label
  (default `NYAFS`);
- `set ramfs andos.address 4096` — load address recorded for normal files;
- `set ramfs andos.sys-address 65535` — load address recorded for `.SYS`
  files.

The boot sector contains the OEM name `ANDOS`, the standard FAT12 BPB
(512 bytes/sector, 4 sectors/cluster, 1 reserved sector, 2 FATs, 112 root
entries, 1600 sectors, media `F9`, 2 sectors/FAT), the volume label and the
`FAT12` filesystem type.  **No PDP-11 boot code is generated**, so the volume
is readable and writable but not bootable.  Both FAT copies and the root
directory are rebuilt; files are allocated contiguously from cluster 2 and
written with their exact u32 length.  Subdirectories become marker entries
with sequential numbers (1, 2, ...), files in them store the parent number,
read-only modes set attribute `0x01`, and empty files have first cluster 0.

Limits: 112 directory entries in total (files plus subdirectory markers), 8.3
names (upper-cased), and the FAT12 data area capacity (397 clusters here).

## Usage

```text
inspect F:\NYAFS\Images\public\ancient\andos-multi.img
load    F:\NYAFS\Images\public\ancient\andos-multi.img
ls
export  F:\TEMP\out\andos

build   layout.yaml fresh.img
store   fresh.img ramfs andos
```

A layout for a fresh volume (800 KiB is fixed):

```yaml
schema: 1
format: andos
size: 800K
options: { label: "NYAFS" }
content: { dir: inputs }
```

## Samples

- `NyaFsTests/Fixtures/andos/andos-800k.img` — generated with the reference
  `mkandos.py` from the real `ANDOS.IMG`: `ANDOS.SYS` (47,104 bytes),
  `HELLO` (12), `DATA` (3000), `TEXT` (16).
- `public/ancient/andos-800k.img` — the real 800 KiB `ANDOS.IMG`
  (`ANDOS.SYS` only).
- `public/ancient/andos-multi.img` — the generated multi-file image.
- Tests: `NyaFsTests/AndosTests.cs`.
- The 800 KiB fixture rebuilt with `store` produces a **byte-identical FAT12
  allocation** (both copies) and the same first clusters; all four files read
  back byte-for-byte.
- The reference writer `mkandos.py` successfully adds a `.BIN` file to an
  image produced by `AndosWriter`; the new file is then visible through the
  reader and an independent FAT/boot/directory checker.
- Extra checks: nested subdirectory markers, read-only attribute, empty files,
  a full 112-entry root, over-112 rejection and an empty volume.
