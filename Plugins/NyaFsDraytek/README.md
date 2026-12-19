# NyaFsDraytek

DrayTek DrayBoot firmware container (`image.draytek-drayboot`, aliases
`draytek`, `drayboot`, `draytek-fw`, `vigor`). Read-only.

Layout (OpenWrt `firmware-utils/src/draytek-drayboot.c`):

```
0x000  u32 BE total image length (including trailing checksum)
0x008  "rDkmfaaryTedecz" signature
0x100  payload (U-Boot, optionally padded kernel/rootfs regions)
end-4  u32 BE one's complement of the 32-bit BE word sum before it
```

The plugin validates the total length and checksum, exposes the payload and,
when a uImage/SquashFS is present inside (combined installer images), splits
it into `kernel` and `rootfs` children. Otherwise a single `payload` child is
returned for the pipeline to inspect/extract.

No vendor sample is in the corpus yet; covered by synthetic builder tests
(`DraytekTests`).
