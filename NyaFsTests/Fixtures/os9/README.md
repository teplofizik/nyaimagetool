# OS-9 RBF test fixture

`os9-test.os9` is a 161 280-byte (35 tracks x 18 sectors x 256 bytes) OS-9 RBF
image created with ToolShed 2.7.0:

```text
os9 format -t35 -st18 -e os9-test.os9
os9 copy hello.txt os9-test.os9,HELLO
os9 makdir os9-test.os9,DATA
os9 copy pattern.bin os9-test.os9,DATA/BIN
os9 copy tiny.txt os9-test.os9,RO
os9 attr -nw -npw os9-test.os9,RO
```

- `HELLO` — `HELLO FROM OS-9 RBF\nSECOND LINE\n` (32 bytes);
- `DATA/BIN` — 3000 bytes of `(i * 7) & 0xFF`;
- `RO` — `read only\n` (10 bytes) with write permission cleared (`--e-re-r`).

The image is validated against ToolShed (`os9 dir -e`, `os9 copy`) and the
reader's content hashes are pinned in `Os9RbfTests`.
