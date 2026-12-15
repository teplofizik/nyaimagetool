# NyaFsMotorola

Motorola P2K firmware containers.

- `image.sbf` (aliases `sbf`, `motorola-sbf`, `p2k-sbf`, `superfile`) —
  read-only. Parses the `P2K Superfile` header and the 16-byte code-group
  headers, exposes groups as `ramdld` / `cg_<address>`. Works with files that
  SBF-Recalc and Flash & Backup split into `.smg` code groups.

```text
load E398_..._1FF.sbf
ls /                         # ramdld, cg_..., ...
extract <file> cg_10080000 out.bin
inspect <file>               # version, build date, groups
```

The group header is `03 02 01 00`, then `u24 BE` payload size and `u32 BE`
load address; the payload follows at +0x10. Groups are stored back-to-back
with a small gap; the parser follows the chain to EOF. This is read-only.

## Samples

- Motorola E398 R372_G_0E.20.9ER (P2K, 29 165 391 B):
  `motofan.ru/downloads/100782/` (`.sbf` inside a RAR), corpus
  `private/vendor-raw/motorola-e398.sbf`.
- SBF-Recalc 1.0.1 (`lpcwiki.miraheze.org/wiki/Firmware_manipulation_guide/Motorola`)
  was used as the split oracle; the E398 `.smg` sizes match the SBF group
  sizes (`RAMDLD`, `CG0`, `CG1`, `CG2`, `CG3`, `CG4`, `CG15`, `CG18`).
- Tests: `NyaFsTests/SbfTests.cs`.
