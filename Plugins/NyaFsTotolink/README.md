# NyaFsTotolink

Totolink `.web` router firmware reader (`image.totolink`, aliases
`totolink`, `totolink-web`, `userdatabin`, `compds`, Priority 109). Read-only.

## Format

Two observed outer shapes:

- **userdata** wrapper (e.g. N600R `TOTOLINK_..._ALL.web`):
  ```
  0x0000  u32 LE 0x00000400
  0x0004  32 ASCII hex chars (MD5)
  0x002C  product string, e.g. "USERDATABIN-C8160R-1C"
  ...     firmware payload (web/COMPDS + Realtek kernel + SquashFS + config)
  ```
- **compds** transition package: starts with `"COMPDS\0"` and carries the
  same kernel + rootfs payload without the userdata wrapper.

Inside, a Realtek `cr6c`/`cs6c` 16-byte big-endian kernel header precedes a
SquashFS 4.0 rootfs. The plugin scans for a validated SquashFS superblock
(`hsqs`, block size power-of-two, `bytes_used`), finds the nearest valid
`cr6c`/`cs6c` header before it, and exposes:

- `kernel` — `cr6c`/`cs6c` kernel header + payload;
- `rootfs` — SquashFS slice sized by `bytes_used`;
- `config` — trailing config text after the rootfs when present.

## Sources / samples

- Totolink N600R V5.3c.7222 and V5.3c.7159 transition `.web` images:
  https://github.com/vietanh910/firmware-totolink-n600r
  (`N600R_V5.3c.7222_B20190724_VN/TOTOLINK_C8160R-1C_N600R_..._ALL.web` and
  `..._transition_ALL.web`)

## Validation

- `NyaFsTests/TotolinkTests.cs`: synthetic userdata and COMPDS images; real
  N600R `USERDATABIN-C8160R-1C` (`kernel @0x4804C`, `rootfs @0x163886`
  size `0x1f0987`) and transition (`COMPDS`, `kernel @0x8000`,
  `rootfs @0x12383a` size `0x1f447e`). The real N600R SquashFS (LZMA
  compression) loads through the pipeline (`/etc` present).

## Limitations

- Layout was validated on the observed Realtek N600R `.web` images; other
  models/vendor tiers may use different headers or encryption and are not
  claimed.
- Read-only; vendor checksums/signatures are reported only when present in
  the header (MD5 hex is exposed as an option) and are not regenerated.
