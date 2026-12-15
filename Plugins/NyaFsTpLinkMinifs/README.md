# NyaFsTpLinkMinifs

Read-only **MiniFS** filesystem used by TP-Link, Mercusys and Mercury RTOS
firmware (Archer C6 v4, RE450, TL-WA850RE, MW301R/MW325R, ...).

## Plugin

- `fs.minifs` (aliases `minifs`, `tplink-minifs`, `mercusys-minifs`,
  `mercury-minifs`)

Supported layouts:

- **v1** — per-file inode (`path[80]`, blob length/offset) + LZMA blobs;
- **v2** — files area with `path MD5`, data length/offset, uncompressed length
  and compression (`lzma`/`raw`); paths are not stored, so extracted names use
  `file_<index>_<md5>.bin`;
- **v3** — shared name table, inodes (directory/file offsets, blob index,
  file offset/length), LZMA blob metadata (8 or 12-byte records, detected from
  the first blob header) and LZMA blobs containing concatenated files.

Read-only; LZMA blobs are decompressed in memory.

## Usage

```
inspect chunk2.bin
load chunk2.bin
ls /web
```

See `FORMAT.md`.

## Samples

- Spec: BANG `minifs`; vendor samples: Archer C6 v4, RE450, TL-WA850RE. Tests: `TpLinkMinifsTests`.
