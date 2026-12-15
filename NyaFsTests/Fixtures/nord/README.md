# NORD fixtures

- `nord-1.bkd` — real 819,200-byte NORD 3.5 disk (`bkdecmd/images/NORD_1.bkd`).
  21 directories and 123 files, a read-only `NORD-10-11v3.5`, and logical
  disks `ДИСК_СТРУК.F:` / `ДИСК_БАЗ.N:` with their files. The catalog ends with
  the NORD 3.5 `status=0377, len/address/length=0177777` record.
- `nord-bk10-v211.bkd` — real 829,440-byte NORD 2.11 disk
  (`NORDBK10.bkd` from the BK catalog). 9 directories and 77 files,
  `AUTOEXEC.BAT` 3,042 bytes and `HELP_NORDv2.11` 23,830 bytes. The catalog
  ends with the NORD 2.x `-?` record.

The same images are in the corpus as `public/ancient/nord-1.bkd` and
`public/ancient/nord-bk10-v211.bkd`.
