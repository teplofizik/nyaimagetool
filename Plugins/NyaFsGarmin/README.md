# NyaFsGarmin

Garmin firmware update container (`.GCD`, format version 100).

Header: `GARMIN` + u16 LE version `100`. Then a stream of records, each with
u16 LE record id, u16 LE payload length and payload:

| Id | Record |
|---|---|
| 1 | checksum (1 byte) |
| 2 | filler (zeros) |
| 3 | main header (9-byte part number or 2-byte HWID) |
| 5 | UTF-8 text (copyright/notes) |
| 6 | descriptor type list (`kind << 12 | id`, variable `kind=4` adds u16 length) |
| 7 | descriptor data (values for the preceding type list) |
| firmware id | firmware data chunk (XOR with descriptor xor key) |
| `0xFFFF` | end (length 0) |

Descriptor fields used:
- `u8 id 10` — XOR key;
- `u16 id 10` — firmware block id;
- `u32 id 21` (or `ids 23/24/25`) — firmware length;
- `u16 ids 9/12/13/20/21` — HWID / version fields;
- `u32 id 26` — firmware load address.

Firmware chunks with `id == 0x05A5` additionally XOR with `0x76` (TrueType
font block). Each block is collected, decrypted and exposed as a child
(`fw_0x<id>.bin` or `fw<index>_0x<id>.bin`).

## Samples

Corpus `private/vendor-raw/`:

- `garmin-sensorhub.gcd` — 142,103 bytes, 2 blocks id `0x0401` (3,792 and
  134,128 bytes);
- `garmin-f5x.gcd` — 8,426,146 bytes, 3 blocks `0x052b` (24,576),
  `0x0505` (93,952), `0x02bd` (8,302,848; ARM firmware, entry/headers are
  preserved);
- `garmin-gup2820.gcd` — 769,199 bytes.

Tests: `GarminTests` (synthetic + real samples). Reference implementation:
`rbran/gcd-rs` (MIT). Read-only; checksum records are walked but not
validated/rebuilt, `.rgn` (older Garmin devices) is not implemented yet.
