# RT-11 fixture

`rt11-256k.dsk` is a 256 KiB (512 x 512-byte blocks) synthetic RT-11 volume
laid out according to the on-disk format used by `velocityboy/rt11fs`:

- directory segment 1 at block 6 (total 4 segments, next segment 2, data at
  block 14);
- directory segment 2 at block 8 (data at block 18);
- entries: `HELLO.TXT` (1 block), `DATA.BIN` (2 blocks), `RO.TXT`
  (protected, 1 block), `SEG2.TXT` (1 block);
- files are contiguous and block-sized, with trailing zero padding.

| File | Blocks | Mode |
| --- | --- | --- |
| `HELLO.TXT` | 1 | 0644 |
| `DATA.BIN` | 2 | 0644 |
| `RO.TXT` | 1 | 0444 |
| `SEG2.TXT` | 1 | 0644 |

The fixture is deliberately small; the regression corpus uses the real RT-11
v5.3 RL02 image `public/ancient/rt11v53.dsk`.
