# OpenVMS ODS-5 / VMS EFS (`fs.ods5`, read/write)

ODS-5 is On-Disk Structure Level 5, the extended Files-11 volume format
introduced in OpenVMS 7.2 on Alpha. "VMS EFS" (Extended File
Specifications) is the name of the OpenVMS feature built on ODS-5: long
names up to 236 8-bit/118 16-bit characters, ISO Latin-1 and UCS-2 names,
preserved case, deep directories (up to 255 levels), symbolic links and
hardlinks. It is not a separate filesystem from ODS-5, and it is unrelated
to the older `NyaFsEducational` `fs.efs` (easy-fs) or SGI `fs.sgi-efs`.

- Plugin: `fs.ods5` (format `ods5`, aliases `ods5`, `ods-5`,
  `files-11-ods5`, `vms-ods5`, `openvms-ods5`, `vms-efs`, `openvms-efs`,
  `efs-vms`; extension `ods5`), **read/write**.
- Code: `Plugins/NyaFsAncientFs/Ods5Format.cs`, `Ods5Reader.cs`,
  `Ods5Writer.cs`, `Ods5FilesystemPlugin.cs`.
- Existing `fs.ods2` remains the ODS-2 plugin; detection is disjoint
  (home block structure level byte high = 5 vs 2).
- Fixture: `NyaFsTests/Fixtures/ods5/ods5-sample.img.gz`, built and checked
  by `tools/checkers/ods5/ods5_tool.py`.
- Tests: `NyaFsTests/Ods5Tests.cs` (independent fixture, writer round-trip,
  auto/default options, invalid input, damaged volumes/fallback, pipeline).

## Differences from ODS-2

The volume layout is the same Files-11 layout as ODS-2 (512-byte blocks,
boot block 0, primary/backup home blocks at LBN 1/2, backup index header at
3, index bitmap at 4, file headers after the bitmap, `BITMAP.SYS` file 2,
MFD file 4) with these ODS-5 changes:

- **Home block**: `HM2$W_STRUCLEV = 0x0501` (level 5, version 1).
  `HM2$W_VOLCHAR` bit 0x40 advertises the `HARDLINKS` volume
  characteristic (the writer always sets it). The other fields, checksums
  (`words 0..28` and `words 0..254`) and `DECFILE11B` format string are
  unchanged. `VOLCHAR` bits above 0x7F are rejected by the reader.
- **Level-5 file headers**: `FH2$W_STRUCLEV = 0x0501`, `FH2$B_IDOFFSET = 40`
  words (byte 80), `FH2$B_MPOFFSET = 202` words (byte 404). The ident area
  is a 324-byte **FI5** record:
  - `FI5$B_CONTROL @0`: name format `0` = ODS-2, `1` = ISO Latin-1,
    `3` = UCS-2 (little-endian in the byte stream);
  - `FI5$B_NAMELEN @1`: byte length of the stored name, including the
    `;version` suffix (up to 248 bytes in `filename[44] + filenamext[204]`
    at FI5 offset 76/120);
  - revision @2, `credate @4`, `revdate @12`, `expdate @20`, `bakdate @28`,
    `accdate @36`, `attdate @44`, `ex_recattr @52`, `hint_lo @60`,
    `hint_hi @68` (all VMS 100-ns timestamps);
  - the FI2 layout is still accepted by the reader for a level-2 header on
    an ODS-5 volume (the writer emits level-5/FI5 headers).
  - The map area (format-3 retrieval pointers) starts at word 202; with
    one contiguous extent the map is 4 words (`ACOFFSET = RSOFFSET = 206`).
  - `FH2$W_LINKCOUNT` is at byte 74 and counts directory names referring to
    the file when hardlinks are enabled (directories use 1).
  - Symbolic links are special files: record attribute byte 20 has file
    organization 4 (`SPECIAL`) and record type 0 (`UNDEFINED`), byte 21 is
    `FAT$C_SYMBOLIC_LINK` = 5 (the pre-8.2 value 4 is also accepted on
    read). The link target is stored in the file data as ISO Latin-1 text.
- **Directory records**: same packed variable-length record layout
  (`size u16 @0`, `version limit u16 @2`, `flags u8 @4`,
  `namecount u8 @5`, name bytes, optional zero pad to even, then 8-byte
  `(version, FID)` entries, terminated by `0xFFFF` per 512-byte block).
  In the flags byte bits 0..2 are the record type (`0` = FID list,
  `1` = link name), bits 3..5 are the name type (`0` = ODS-2,
  `1` = ISO Latin-1, `3` = UCS-2), bits 6..7 are reserved; records are
  sorted caseblind by name. `namecount` is byte length (`UCS-2` must be
  even). Directory files still carry the `.DIR` type (`NAME.DIR`) and the
  reader strips that suffix; files without a type use a trailing `.` in
  their on-disk name and the reader strips one trailing dot. Names are
  case-preserving but matched case-insensitively, as on OpenVMS.
- Names are validated as ODS-5 ISO Latin-1/UCS-2 names: no C0 controls,
  DEL, `" * \ : < > / ? |` or NUL; periods are allowed in names; length is
  up to 236 bytes including name/type delimiter and `.DIR` where relevant.
  Hardlinks are separate directory entries sharing one FID/header; the
  header's `linkcount` must match the number of names.

## Reader

`Ods5Reader` scans LBN 1..99 for a valid level-5 home block (primary or
backup), validates `DECFILE11B`, checksum and geometry, reads the index
header and `INDEXF.SYS` retrieval pointers, and walks directories from the
MFD `(4,4)`. It decodes ODS-5 directory name flags (ODS-2/ISO Latin-1/
UCS-2), handles multiple versions by keeping the highest version,
case-insensitive name matching, long/deep directories (guarded at 64
levels in the universal model), symbolic links, hardlink identities
(`InodeId = file number`, `LinkCount` from the header when
`HARDLINKS` is set), UID/GID/permissions and VMS timestamps. Unsupported
special files (FIFO/char/block), malformed records, bad names or missing
headers set `IsComplete = false` with bounded/partial output; a missing
home block or corrupt index header throws `InvalidOperationException`.
ODS-5's 236-byte name and UCS-2 names are mapped to Unicode strings in the
universal model; VMS-escaped display syntax (`^` escapes, pseudonames) is
not needed because original names are decoded directly.

Limitations: no version history (only the latest version is exposed), no
ACLs/quota/security descriptors, no record-oriented RMS interpretation, no
recovered deleted files, no devices/FIFO/socket representation, and the
reader assumes 512-byte blocks and the canonical contiguous header layout
written by the plugin. Only stored (non-compressed) file data exists in
ODS-5.

## Writer

`Ods5Writer` creates a fresh ODS-5 volume with the canonical Files-11
layout:

- Options (prefix `ods5`):
  - `name`: volume label (ASCII printable, up to 12 characters, default
    `NYAODS5`);
  - `blocks`: volume size in 512-byte blocks (`0` = from `FsSize` or
    auto-fit);
  - `maxfiles`: header/bitmap capacity (`0` = auto rounded to 64, otherwise
    at least the highest assigned FID);
- `FsSize` (if set) must be a multiple of 512 and agrees with `blocks` when
  both are supplied. Auto-fit leaves slack and caps output to 2 GiB
  in-memory.
- Reserved root files `INDEXF.SYS`, `BITMAP.SYS`, `BADBLK.SYS`,
  `000000.DIR`, `CORIMG.SYS` are generated with FIDs `(1,1)`..`(5,5)`;
  user files start at FID 6.
- Supports regular files, directories, symbolic links (Latin-1 targets,
  non-empty, up to 512 KiB) and hardlinks (shared FID/header, `LINKCOUNT`,
  `HARDLINKS` characteristic). ODS-5 names are encoded as ODS-2 format when
  they fit the traditional uppercase 39.39 grammar, ISO Latin-1 if all
  characters are <= U+00FF, otherwise UCS-2; header names include `;1`.
- Rejects devices/FIFO/socket, xattrs, invalid names/characters, duplicate
  names differing only in case, reserved root names, overly long names,
  invalid symlink targets, invalid label/blocks/maxfiles/sizes and depth
  >64. All files/directories use one contiguous format-3 extent.

## Validation / fixtures

- `tools/checkers/ods5/ods5_tool.py`:
  - `gen <fixture.img.gz>` independently builds a 1 MiB (2048-block)
    ODS-5 fixture (`ODS5FIX`, maxfiles 128, hardlinks characteristic):
    mixed-case/Latin-1/UCS-2 names, long names with multiple periods,
    200000-byte file, empty file, type-less file, symlink, hardlink pair,
    dotted directory tree, empty directory, 60-entry directory and a
    12-level deep directory chain;
  - `check <image[.gz]>` validates home/backup blocks and checksums,
    level-5 headers/FI5 fields/ident names/offsets/maps, directory flags
    and name encoding, hardlink `linkcount` vs names, symlink special
    attributes, storage/index bitmaps, header slots and SHA-256 of files.
- The fixture passes the Python checker; C# writer output (`1024x512`
  round-trip image) also passes the Python checker independently.
- Structure reference: OpenVMS ODS-5 documentation (Extended File
  Specifications) and the Linux ODS/5 driver by Hartmut Becker / Roman
  Hargrave (`linux-ods5`, `ods5_fs.h` structs, home/FI5/directory layout,
  symlink and hardlink semantics). No real OpenVMS system or ODS-5 disk
  image was available in this environment, so no OpenVMS/mount oracle was
  run; the implementation is checked by the independent Python tool and
  C# reader/writer round-trips.
