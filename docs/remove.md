# `remove` (local files)

`remove` deletes **host** files and directories from a `.nyas` script (for
example, intermediate images produced by tests).  It is not the filesystem
`rm` command: `rm` deletes entries inside the loaded rootfs, `remove` works on
the local disk.

```
remove <path> [<path> ...]
remove -f <path> ...       # ignore missing paths
```

Examples:

```text
load F:/TEMP/rootfs.sqfs
file /etc/new.conf new.conf 644 0 0
store F:/TEMP/out.sqfs ramfs squashfs
remove F:/TEMP/rootfs.sqfs F:/TEMP/out.sqfs

# cleanup a whole scratch tree
remove -f T:/nyafs-temp/build
```

Safety rules:

- a filesystem root (`C:\`, `/`) is refused;
- a missing path is an error unless `-f`/`--force` is given;
- directories are removed recursively;
- `rm` (inside the image) and `remove` (host) are intentionally separate.
