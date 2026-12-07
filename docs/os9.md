# OS-9 RBF (`fs.os9`, read-only)

RBF is the random-block file manager used by 6809 OS-9 (CoCo OS-9 Level 1 and
Level 2) and compatible systems.

- Plugin: `fs.os9` (aliases `rbf`, `os9rbf`, `os-9`, `coco-os9`), **read-only**.
- Code: `Plugins/NyaFsAncientFs/Os9Rbf{Reader,FilesystemPlugin}.cs`.
- Extensions: `os9` (detection is content-based, so `.dsk` images work too).

## Layout

- LSN0: `DD.TOT` (3 bytes), `DD.TKS` (sectors/track), `DD.MAP` (bitmap bytes),
  `DD.BIT` (sectors per bitmap bit), `DD.DIR` (root file-descriptor LSN),
  owner/attributes, disk ID/format, creation date and the 32-byte disk name.
- LSN1: allocation bitmap (`DD.MAP` bytes).
- A **directory entry** is 32 bytes: a 29-byte name (the last character has the
  high bit set) followed by a 3-byte LSN of the file descriptor.
- A **file descriptor** is one sector: `FD.ATT`, owner/group, modification date,
  link count, 4-byte size, creation date and 48 five-byte segments
  (`3-byte LSN + 2-byte sector count`). Data is read from the segments in order
  and truncated to `FD.SIZ`.
- Attribute bits: `0x80` directory, `0x01/0x02/0x04` owner read/write/execute,
  `0x08/0x10/0x20` public read/write/execute. Directories become mode `0755`;
  files with no write bits become `0444`, otherwise `0644`.
- The sector size is derived from `image length / DD.TOT` (256 or 512 bytes), so
  35/40/80-track Level 1/2 images work without a separate geometry table.

## Notes

- directories contain `.` and `..` entries; they are skipped, and directory
  recursion is protected against loops;
- hard-linked files (the same FD LSN from several entries) are exposed as
  separate files with the same content;
- OS-9 does not store Unix-style group/other permissions; the owner/public bits
  are mapped as described above;
- read-only (no writer yet).

## Verification

- fixture `NyaFsTests/Fixtures/os9/os9-test.os9` (ToolShed `os9 format` +
  `os9 copy`, 35T/18S/256B): text `HELLO`, `DATA/BIN` (3000 bytes), read-only
  `RO`;
- real Tandy OS-9 Level 1 v02.01.00 system disk
  (`public/ancient/os9-l1v201b.dsk`): 85 modules + 5 definition files, matching
  `os9 dir -e`; `MODULES/ioman`, `MODULES/sysgo`, `MODULES/rbf.mn` and
  `DEFS/OS9Defs` match `os9 copy` byte-for-byte (SHA-256 for `ioman` is pinned
  in the test);
- a 360K OS-9 Level 2 development disk (80 tracks) also reads correctly;
- `Os9RbfTests` covers the fixture, the real disk and the plugin/pipeline path.

References: ToolShed (`librbf`, `include/os9path.h`),
<https://github.com/nitros9project/toolshed>, OS-9 RBF documentation.
