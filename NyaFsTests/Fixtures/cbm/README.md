# Commodore DOS test fixtures

Generated with `cc1541` 4.2 (https://github.com/rtlprmft/cc1541):

```text
cc1541 -n "NYAFS 1541" -i "64 1" \
    -f HELLO -T SEQ -w hello.seq \
    -f DATA  -T PRG -P -w pattern.prg \
    -f NOTES -T USR -w hello.seq \
    d64-test.d64
```

The same command with `-n "NYAFS 1571"` / `d71-test.d71` and
`-n "NYAFS 1581"` / `d81-test.d81` produces the other two images.

- `hello.seq` — `HELLO FROM CBM 1571\nSECOND LINE\n` (32 bytes);
- `pattern.prg` — 1000 bytes of `(i * 7) & 0xFF`;
- `DATA` is write-protected (`-P`, directory flag `0x40`).

CBM DOS stores only whole 254-byte data blocks, so `HELLO`/`NOTES` read as
254 bytes and `DATA` as 1016 bytes; trailing zero padding recovers the original
32/1000 bytes. The reader is cross-checked against `cc1541 -X` (content
SHA-256, names and protected flags) for all three images.
