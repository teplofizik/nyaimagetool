# Haiku package (HPKG)

Haiku packages (`.hpkg`, HPKG format 2.x) are read and written by the
`HpkgFilesystemPlugin` in the same `NyaFsBfs` assembly as BFS (`fs.hpkg`,
aliases `haiku-hpkg`, `haiku-package`, `hpkg-package`).

An `.hpkg` is a package archive with its own filesystem tree, package metadata
and compressed data heap — not a mountable disk filesystem (Haiku's
`packagefs` is the runtime virtual filesystem that combines installed
packages).

## Format

- 80-byte big-endian header: magic `hpkg`, format version 2 (minor 1), total
  size, heap compression (`none`/`zlib`/`zstd`), chunk size (64 KiB), compressed
  and uncompressed heap sizes, package attributes/TOC lengths and string table
  statistics.
- The heap is a compressed stream of 64 KiB chunks; for compressed heaps a
  `uint16` big-endian table of chunk sizes minus one sits at the end of the
  heap (the last chunk size is implied). A chunk stored with compressed size
  equal to its uncompressed size is raw.
- The uncompressed heap holds file/xattr data followed by the TOC section and
  the package attributes section (in that order). Each section starts with its
  NUL-separated string table (terminated by an extra NUL).
- Sections contain an attribute tree encoded as LEB128 tags: 7-bit attribute id,
  3-bit type (`int`, `uint`, `string`, `raw`), has-children bit and 2-bit
  encoding (integer width, inline/table string, inline/heap raw). A zero tag
  terminates each child list.
- The TOC tree uses `dir:entry` string attributes; entries carry `file:type`
  (0 file, 1 directory, 2 symlink), `file:permissions`, `file:*time` (seconds)
  and optional nanos, `file:attribute` (name with `file:attribute:type` and
  `data`), `data` (inline ≤ 8 bytes or heap offset/size) and `symlink:path`.
- Package attributes use `package:*` ids (`name`, `summary`, `description`,
  `vendor`, `packager`, `flags`, `architecture`, version major/minor/micro/
  revision/prerelease, `license`, `install-path`, `provides`, ...).

## Reading

The reader supports all three heap compressions (none, zlib, zstd —
`ZLibStream` / `ZstdSharp`), decodes chunks lazily into a small chunk cache,
exposes the package metadata through properties on `HpkgReader`
(`PackageName`, `PackageSummary`, `PackageVendor`, `PackageArchitectureText`,
`PackageVersion*`, ...), and presents the TOC tree as a read-only filesystem:

- directories, regular files, symlinks, permissions (low 12 bits), create/
  modify times (with nanoseconds when present) and extended attributes;
- default permissions per file type as in Haiku (0644 file, 0755 directory,
  0777 symlink) unless overridden;
- `uid`/`gid` are reported as 0 (HPKG stores user/group names, which the
  universal model does not carry), and root directory info is `0:0 0755`.

## Writing

Options (`set ramfs hpkg.<name> <value>`):

| Option | Values | Default | Meaning |
|---|---|---|---|
| `name` | string | `nyafs` | `package:name` |
| `version` | `major[.minor[.micro]][-prerelease]` | `1.0.0` | Package version |
| `revision` | integer | `1` | Version revision (0 = omit) |
| `arch` | `any`, `x86`, `x86_gcc2`, `source`, `x86_64`, `ppc`, `arm`, `m68k`, `sparc`, `arm64`, `riscv64` | `x86_64` | Architecture enum |
| `summary` | string | name | Package summary |
| `description` | string | empty | Package description |
| `vendor` | string | `NyaImageTool` | Vendor |
| `packager` | string | `NyaImageTool` | Packager |
| `license` | string | empty | License string |
| `install-path` | string | empty | Install path (e.g. `/boot/system`) |
| `compression` | `none`, `zlib`, `zstd` | `zlib` | Heap chunk compression |

The writer emits a complete format 2.1 package with a package attributes
section (including `package:provides` with the package version), a TOC tree,
inline raw values for data/xattrs ≤ 8 bytes and heap values for larger ones.
It supports regular files, directories and symlinks only (HPKG has no device,
FIFO or socket nodes). It keeps `.PackageInfo` if it is present in the tree but
does not synthesize one.

Limitations:

- Package metadata is generated from the options on write; it is not carried by
  the universal filesystem model across `load` → `store`.
- Extended attribute type codes are not stored in the universal model. The
  writer maps common Haiku names (`BEOS:TYPE`, `BEOS:APP_SIG`, `BEOS:APP_FLAGS`,
  `BEOS:FILE_TYPES`, `BEOS:ICON`, `META:*`) to their usual four-character codes
  and uses `CSTR` for others.
- Numeric uid/gid are not written (HPKG stores optional user/group names).
- The reader holds the package in memory as a `byte[]`; the writer also builds
  the whole package in memory.

## Verification

- Real HaikuDepot fixtures:
  `NyaFsTests/Fixtures/hpkg/2048-1.1.1-1-x86_64.hpkg` (zlib heap, 30 649 B)
  and `2048-1.1.1-1-riscv64.hpkg` (zstd heap, 27 063 B). The reader checks
  package metadata (`2048`, version 1.1.1-1, vendor `Haiku Project`, architecture
  `x86_64`/`riscv64`), the 3 top-level entries, `/apps/2048` (mode 0755, 92 709 B
  on x86_64, SHA-256 `5a9d3fd4...`, 88 789 B on riscv64), `.PackageInfo`, the
  deskbar symlink, MIME-database xattrs and full xattr values.
- The plugin import test walks the real package through `BaseFsReader` into the
  universal model.
- Writer round-trips (none/zlib/zstd) cover metadata, nested directories,
  symlinks, empty and inline files, a 150 000-byte file across several chunks,
  a 3000-byte heap xattr, small/inline xattrs, names with Unicode and 200
  characters, and exact timestamps with nanoseconds.
- CLI smoke: `load 2048-1.1.1-1-x86_64.hpkg`, `ls /`, then `store` with default
  (`zlib`), `zstd` and `none`; an independent Python parser (zlib + `zstd -d`
  chunk decompression) compared every TOC entry, content and xattr against the
  original fixture: 11/11 entries match for all three outputs.
