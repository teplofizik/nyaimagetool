# `inspect` content analysis

Unknown firmware dumps often have no useful magic at the top level.  `inspect`
can print cheap content statistics per node (root and every sub-image):

```
inspect firmware.bin --analyze      # entropy + strings + magic
inspect firmware.bin --entropy
inspect firmware.bin --strings
inspect firmware.bin --magic
```

Example for a Whatsminer kernel blob:

```
wm_kernel.bin (root)  [Unknown/?] 33554213 bytes
  entropy=7,999 (sample 16777216 bytes)
  strings=194572, printable=38,0 %
  magic=1b1f8b0800000000000203ec5b0d7014
```

What the fields mean:

- `entropy` — Shannon entropy in bits/byte (0 = constant, ~8 = compressed or
  encrypted data);
- `strings` — number of printable ASCII runs of at least 4 bytes, and the
  printable byte ratio;
- `magic` — first 16 bytes of the node as hex.

At most 16 MiB per node is sampled, so `--analyze` stays cheap on multi-GB
images.  Combine it with `--hash` for a full fingerprint:

```
inspect firmware.bin --analyze --hash=sha256
```
