# NyaMcuFs fixtures

Source: <https://github.com/teplofizik/nyamcufs> (MIT), NyaMcuFs format v1
(`docs/format.md`, `tools/nmfs_gen.py`).

- `romfs.bin` — 227-byte official `examples/short_files/romfs.bin` example:
  `hello.txt` (17 B), `empty.txt` (0 B), `docs/readme.txt` (11 B) and
  `docs/notes/note.txt` (4 B).
- `tree.bin` — 556-byte image generated with `tools/nmfs_gen.py --data-align 4`
  from: `hello.txt`, `dir/space name.txt`, `dir/nested/binary.bin`
  (bytes 0..255), `dir/nested/пример.txt` (UTF-8), plus `empty-dir/`.
