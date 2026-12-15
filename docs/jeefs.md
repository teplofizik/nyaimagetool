# JEEFS (JetHome EEPROM filesystem)

A small flat filesystem used by JetHome devices for the onboard EEPROM
identity/calibration data (~4–8 KiB). The image starts with a signed board
identity header, followed by a singly-linked list of files.

- Plugin: `fs.jeefs` (aliases `jethome`, `jethome-eeprom`,
  `jethome-eeprom-fs`), read + write.
- Code: `Plugins/NyaFsMcuFs/Jeefs{Image,Reader,Builder,FilesystemPlugin}.cs`.
- Reference: <https://github.com/jethome-iot/jeefs>
  (`docs/format/header-*.md`, `docs/format/filesystem-v1.md`,
  `docs/format/device-identity-v1.md`).

## Board header

Magic `"JETHOME\0"` at offset 0, all multi-byte fields little-endian.
Version at offset 8 selects the header size:

| Version | Size    | Notes                                            |
|---------|---------|--------------------------------------------------|
| 1       | 512     | obsolete, `modules[16]` at 180, CRC over 0–507   |
| 2       | 256     | compact, no signature                            |
| 3       | 256     | fielded production: ECDSA signature @180, timestamp @244 |
| 4       | 256     | current; same bytes as v3, board-scoped identity |

Common fields (v2–v4): byte 9 `signature_version` (0 none, 1 secp192r1,
2 secp256r1), byte 10 `fs_version`, byte 12 boardname, 44 boardversion,
76 serial, 108 USID, 140 CPUID (v4 renames 76 to board serial), 172 MAC[6],
180 signature[64], 244 timestamp, and CRC32 (zlib) at `size-4` over
`0..size-5`. The first fields (name/version/serial/USID/CPUID/MAC) are at
the same offsets in v1.

`fs_version`: `0` = no filesystem (empty file area regardless of content),
`1` = the layout below, anything else = unsupported.

## Files

Each file is a 28-byte header followed immediately by its data:

| Offset | Size | Field             | Notes                              |
|--------|------|-------------------|------------------------------------|
| 0      | 16   | name              | printable ASCII, NUL-terminated    |
| 16     | 2    | dataSize          | little-endian, 1..32767            |
| 18     | 4    | crc32             | CRC32 of the data bytes            |
| 22     | 2    | nextFileAddress   | absolute offset of the next header |
| 24     | 4    | headerCrc32       | CRC32 of header bytes 0..23        |

The first file starts at the header size. `nextFileAddress = 0` (an erased
`0xFFFF` also works) terminates the chain. Files are contiguous and
compaction is automatic — no gaps, no fragmentation, no directories,
permissions or timestamps. The reserved `device.id` file (a 256-byte
`JHDEVID` record with model, serial, hardware revision and its own CRC)
is always placed first.

Empty space may be `0x00` or `0xFF`; inside structures (header padding,
name field tail) padding is `0x00`. A slot whose name starts with `0x00`
or `0xFF` is unwritten; a written name with a bad header CRC or an empty
size is corruption (the reader stops and reports an incomplete image).

## Usage

```
load  F:\TEMP\eeprom_full_dump.bin
ls /
cat /device.id
```

`store` writes the filesystem back. The board header loaded from the image
is preserved (name, serial, USID, CPUID, MAC, signature, timestamp); only
`fs_version` and the header CRC are refreshed, so an unmodified image
round-trips byte-for-byte. Note that refreshing CRC does **not** re-sign the
header — any change to protected fields invalidates the ECDSA signature.

```
store out.bin ramfs jeefs
load  out.bin all jeefs      # force even if the header magic is damaged
```

Limits enforced by the writer:

- names: printable ASCII, at most 15 bytes (a full path such as `etc/x` is
  used as a single flat name because the format has no directories);
- files: 1..32767 bytes, no symlinks/devices/fifos;
- image: at most 65535 bytes (`uint16_t` offsets).

## Notes

- The fixture `NyaFsTests/Fixtures/jeefs/eeprom-8k.bin` is a real 8 KiB
  dump: header v4 (`JXD-CPU-E1ETH`, board `1.4`, MAC `F0:57:8D:01:01:FC`)
  with one `device.id` file (256 bytes, CRC32 `0x2144DF1C`).
- Tests: `NyaFsTests/JeefsTests.cs` (parse, CRCs, builder round-trip,
  pipeline load/store, rejection of invalid files).
