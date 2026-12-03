# NyaFsSonyEricsson

Sony Ericsson A1/A2 firmware containers (`BABE`, `.mbn` / `.fbn`).

- `image.babe` (aliases `babe`, `se-babe`, `se-mbn`, `se-fbn`, `sony-ericsson`) —
  read-only. The BABE header is followed by code/data blocks with load
  addresses; each block is exposed as `blk_<address>`:

```text
load K750_R1CA021_MAIN_EU_2_CL_RED49.mbn
ls /                     # blk_44020000, blk_44020ee0, ...
inspect <file>           # version, color, platform, cid, block list
extract <file> blk_45400000 out.bin
```

In the K750 sample the main image has 285 blocks starting at `0x44020000`, the
FS image has 81 blocks at `0x45400000` (semcfs), the restore image has 4 blocks
at `0x44140000`.

See [FORMAT.md](FORMAT.md).

## Samples

- `archive.org/details/k750i_r1ca021_red49_vodafone` — K750 service package:
  `main/*.mbn` (18 179 251 B), `fs/*.fbn` (5 245 533 B), `restore/*` (263 076 B).
- Spec/implementation: `farid1991/seftool` `src/emp/v3/babe.{c,h}` (GPL-2.0).
- Corpus samples: `private/vendor-raw/se-k750-main.mbn`,
  `private/vendor-raw/se-k750-fs.fbn`. Tests: `BabeTests`.
