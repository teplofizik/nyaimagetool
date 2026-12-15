# NyaFsBdl

BDL firmware package reader (`image.bdl`, aliases `bdl`, `ibdl`, `ipkg`).

Used by devices whose updates are a `ibdl` container with one or more `ipkg`
packages (HP and similar embedded vendors).

## Layout (little-endian, packed)

Header (2345 bytes):

| Offset | Field |
|---|---|
| `0x0000` | `ibdl` |
| `0x0004` | file version [8] |
| `0x000C` | u32 unknown |
| `0x0010` | u32 package count |
| `0x0014` | unknown [12] |
| `0x0020` | date [256] |
| `0x0120` | manufacturer [256] |
| `0x0220` | model [256] |
| `0x0320` | unknown [9] |
| `0x0329` | version [256] |
| `0x0429` | info [1280] |

Then `package count` × (u64 offset, u64 size), absolute offsets.

Package header (1085 bytes): `ipkg`, unknown [12], u32 entry count,
unknown [12], version [256], manufacturer [256], name [256], unknown [285].

Entry (276 bytes): name [256], u64 data offset (relative to the package),
u64 data size, u32 CRC32.

## Plugin

- verifies `ibdl`, the package list bounds and every `ipkg` header;
- exposes each file as a lazy child (`package/name` when there are several
  packages) with the entry CRC reported in the description;
- options: file version, date, manufacturer, model, version, package summary.

Read-only.

Validated with synthetic packages (two files, one `ipkg`); no vendor sample in
the corpus yet. Layout source: `theubusu/unixtract` `src/formats/bdl` (MIT).

## Samples

- Spec: https://github.com/theubusu/unixtract (`src/formats/bdl`). No public `.bdl` sample found - synthetic fixtures in `NyaFsTests/BdlTests.cs`.
