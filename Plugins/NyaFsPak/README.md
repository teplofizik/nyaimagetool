# NyaFsPak

Reolink and Swann camera/NVR `.pak` firmware (`IPC_5174MP8M.136_...`, `*.pak`).

- `image.pak` (aliases `pak`, `reolink`, `reolink-pak`, `swann`, `swann-pak`) —
  read-only container. Sections are exposed as lazy children, so `kernel`
  (uImage), `fs` (SquashFS) and `uitron` (Novatek BCL1) are detected by the
  usual plugins.

```text
load IPC_5174MP8M.136_20121001.D400... 
ls /            # loader ext uitron uboot kernel fs
load.sub <file> fs
```

See [FORMAT.md](FORMAT.md) for the header layout.

## Samples

- Format spec: `pakler` 0.2.0 (MIT) and `reolinkfw`; firmware index with download URLs: https://github.com/AT0myks/reolink-fw-archive (`pak_info.json`). Corpus sample: `private/vendor-raw/reolink-d400-136-20121001.pak`. Tests: `PakTests`.
