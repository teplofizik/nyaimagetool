# NyaFsWhatsMiner

Read-only reader for MicroBT WhatsMiner all-in-one firmware packages
(`Whatsminer-M*x-all-*.bin`, magic `3F 0A 64 AE`).

The package header at `0x80` contains a small table of per-model payloads
(names such as `h6os`, `h616`, `1920` + `h3`/`h6os`/`h616`) and their
`(offset,size)` ranges.  Payloads are exposed as lazy children, so `inspect`
and `extract` work without loading the whole 100+ MB file:

```
inspect Whatsminer-M3x-all-20220210.18.bin
  h6os       6.6 MB
  h616      14.6 MB
  1920-h3   22.4 MB
  1920-h6os 25.6 MB
```

The model payloads are vendor-packed (encrypted/compressed); the plugin does
not decrypt them.  Use `inspect <file> --analyze` on a child to look inside.

The original `.bin` is never modified; `store` passes it through unchanged.

## Samples

- References: https://github.com/mekas17/whatsminer-fw, https://github.com/Hitsxx/Whatsminer, https://github.com/zurylostboys/WhatsMiner-firmware, https://github.com/skot/whatsminer-test-image. Corpus sample: `private/vendor-raw/Whatsminer_m2x_m3x_m5x_02_2024.bin`. Tests: `WhatsMinerTests`.
