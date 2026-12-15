# Apple DOS 3.3 test fixture

`dos33-test.dsk` is a 140 KiB Apple II DOS 3.3 disk (35 tracks x 16 sectors x
256 bytes, DOS sector order) created with `mkdos33fs` from
[dos33fsprogs](https://github.com/deater/dos33fsprogs) 2019-era, then populated
with `dos33`:

- `HELLO` — text (`T`), 2 sectors, locked (read-only); content:
  `HELLO DOS 3.3\nSECOND LINE\n`
- `DATA` — binary (`B`), 5 sectors; 1000 bytes of pattern `(i * 7) & 0xFF`,
  load address `$2000` (DOS stores the 4-byte load/length header in the file)
- `BASIC` — Applesoft (`A`), 2 sectors; the same text stored as a BASIC program
  body

The image is written in DOS logical sector order, i.e. a plain `.dsk`.  The
reader also accepts ProDOS-ordered images (`.po`, and the output of the WOZ/SCP
decoders), translating DOS sector numbers through the standard
DOS-to-ProDOS interleave table.
