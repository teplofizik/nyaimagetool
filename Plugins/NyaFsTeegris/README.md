# NyaFsTeegris

Samsung **TEEGRIS** support: the `TZAR` archive (`startup.tzar`) used by the
TEE userspace on Exynos devices.

- `fs.tzar` (aliases `tzar`, `teegris`, `tzdev`) — read-only flat archive with
  slash-separated paths. Directories are synthesized from the names, so
  `ls`/`extract` work as on a normal filesystem.

```text
load startup.tzar
ls /
ls /bin/arm
extract out/
```

Layout: 16-byte header (`7F A5 54 41` magic, flags, total size, file count),
then `i32 name_len, i32 data_len, name (NUL-terminated), data` records.

See [FORMAT.md](FORMAT.md) for the full description.
