# Archives (`archive` command)

`load file.tar` loads a tar as a filesystem (round-trip). The `archive` command
works with an archive as a container of files and feeds selected entries to the
normal image pipeline.

## Commands

```text
archive list    <archive>
archive load    <archive> <entry> [type [format]]
archive extract <archive> <entry> <outfile>
archive loadall <archive> [filter]
```

- `list` — print entries with size and auto-detected kind/format
  (`rootfs 1925120 Filesystem/squashfs`, `uImage 1199526 Unknown/legacy -> Kernel/legacy`).
- `load` — load one entry into the session; `entry` may be an exact name,
  `#N` (index from `list`), or a `*`/`?` wildcard.
  `type` is `auto|kernel|ramfs|fs|devtree|all`; `format` is an optional image
  format hint (e.g. `squashfs`, `legacy`, `cpio`).
- `extract` — write one entry byte-for-byte to a local file.
- `loadall` — load the first filesystem, kernel and devicetree found; extra
  entries of an already loaded kind are skipped (use `archive load` to choose a
  specific one). `filter` accepts `*`/`?`.

Examples:

```text
archive list  fw.tar
archive load  fw.tar rootfs
archive load  fw.tar uImage kernel
archive load  fw.tar rootfs ramfs squashfs
archive extract fw.zip images/rootfs.squashfs F:\TEMP\rootfs.bin
archive loadall fw.tar
```

## Supported formats

Archive formats are registered as plugins (`NyaFs.Archives.ArchivePlugin`) and
are listed by `help` under **Archive formats** as well as by
`help <archive-format>`.

| Format | Plugin | Extensions |
|---|---|---|
| `zip` | `archive.zip` | `.zip` |
| `tar` | `archive.tar` | `.tar`, `.tar.gz`, `.tgz`, `.tar.bz2`, `.tbz2`, `.tbz`, `.tar.xz`, `.txz`, `.tar.zst`, `.tzst`, `.tar.lzma`, `.tlz` |

TAR compression is handled by the compressor plugins (gzip, bzip2, xz, zstd,
lzma, lzo). ZIP is read with `System.IO.Compression`.

## Adding an archive format

Create a plugin deriving from `NyaFs.Archives.ArchivePlugin`:

```csharp
public class MyArchivePlugin : ArchivePlugin
{
    public MyArchivePlugin() : base("archive.my", "my") { }

    public override string[] Aliases => new[] { "myarchive" };
    public override string[] Extensions => new[] { ".my" };
    public override int Priority => 80;

    public override bool DetectArchive(ImageData Data) { ... }
    public override IArchive Open(byte[] Data, out string Error) { ... }
}
```

Register built-ins in `NyaFs/ImageFormat/Plugins/BuiltinPlugins.cs` (`Archives`),
or ship it as an external plugin DLL: `PluginRegistry.AddPlugin` recognises
`ArchivePlugin`, and `help`/`archive` pick it up automatically.

## Limits and behaviour

- `list` auto-detects entries up to 256 MiB; larger entries are shown without
  detection.
- `load` refuses entries larger than 1 GiB.
- Entries are read into memory; no path traversal/extraction to disk is
  performed except explicit `archive extract`.
- Archives are not rebuilt: `store` writes the loaded filesystem/kernel/image,
  not the original zip/tar. Use `extract`/`store` separately.
- 7z/rar are not implemented yet (would need a new archive plugin/package).
