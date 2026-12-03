# NyaFsParrot

Parrot PLF firmware (`PLF!`) for AR.Drone, Bebop and SkyController.

- `fs.plf` (aliases `parrot`, `plf`, `parrot-plf`) — read-only filesystem view:
  the `0x09` entries form the `/etc`, `/boot`, ... tree (files, directories,
  symlinks, gzip-compressed contents) and the partition blobs are exposed as
  `part_*` files in the root (`part_boot`, `part_install`, `part_config`,
  `part_partitions`, `part_raw`).

```text
load bebop2_update.plf
ls /
ls /etc
export out/                 # or: extract <file> /etc/passwd out/passwd
```

Partition blobs are returned as stored (the `part_partitions`/nested `part_install`
PLFs can be exported and loaded again; gzip payloads are unwrapped by the usual
compressor plugins).

See [FORMAT.md](FORMAT.md).

## Samples

- Parrot firmware server: `https://firmware.parrot.com/Drones/...` (e.g.
  `https://firmware.parrot.com/Drones/090c/4.7.1/ALL/bebop2_update.plf`,
  25 278 808 bytes). Versions index: `https://firmware.parrot.com/Versions/index.html`.
- Format reference: `InfectedPacket/vulture` (`plf.bt`, `vulture.py`, MIT).
- Corpus sample: `private/vendor-raw/parrot-bebop2-4.7.1.plf`. Tests: `PlfTests`.
