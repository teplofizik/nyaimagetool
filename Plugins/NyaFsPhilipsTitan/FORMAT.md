# Philips Titan OS / Novatek firmware format

Reference: https://github.com/abbguslof/philips-titanos-tools
(`docs/research/03-firmware-container-timg-pimg-nfsb.md`, `tools/firmware/parse_timg.py`,
`tools/nfsb_verity.py`). Verified by the project on
`PH_2K25_ALL_EU_NT72690_TPN256E_V056.002.236.191_upgrade.pkg` (1.53 GB).

## Classic `TIMG`

| Offset | Field |
|-------:|-------|
| 0x0000 | magic `TIMG` |
| 0x0008 | u64 payload length (LE) |
| 0x0010 | 16-byte MD5 of the payload (0x120..EOF) |
| 0x0120 | first `PIMG` header |

`PIMG` header (0x488 bytes, LE):

| Offset | Field |
|-------:|-------|
| 0x00 | magic `PIMG` |
| 0x08 | u64 payload length |
| 0x10 | 16-byte MD5 of the unencrypted payload |
| 0x20 | name (32 bytes, e.g. `fs0`, `ap0`, `apext0`) |
| 0x30 | target device/partition (64 bytes) |
| 0x70 | compression: `enc=none` / `enc=gzip` |
| 0x84 | flags (e.g. `DUAL-PART-BURN`) |

`enc=gzip` is a normal gzip stream. Components are back-to-back and end at
`0x120 + payload_length`.

## `TIMGPKGVER40` (Titan OS 2023+)

| Offset | Field |
|-------:|-------|
| 0x0000 | magic `TIMGPKGVER40` (12 bytes) |
| 0x0120 | `PPCH`/vertbl partition table (variable length) |
| first PIMG | first component header |

`PIMG` header (0x460 bytes, LE):

| Offset | Field |
|-------:|-------|
| 0x00 | magic `PIMG` |
| 0x04 | u32 payload length |
| 0x08 | 16-byte MD5 of the stored (encrypted) payload |
| 0x18 | name (16 bytes: `vertbl`, `xboot`, `kernel`, `fs`, `ap`, ...) |
| 0x28 | target device/partition (32 bytes) |
| 0x48 | compression after decryption: `none` / `gzip` |

There is no container-level length/MD5; components are back-to-back to EOF.
Every payload is vendor-encrypted with a fixed key (the `compression` field
describes the state after decryption). The keys are not in this plugin; use
`unixtract` for decryption.

## NFSB

A decompressed `fs`/`ap`/`apext` payload starts with a 0x1000-byte NFSB header,
followed by the data (SquashFS 4.0 LZO) and the dm-verity hash tree. Header
fields are **big-endian**:

| Offset | Field |
|-------:|-------|
| 0x00 | magic `NFSB` |
| 0x04 | version |
| 0x05 | verity version |
| 0x06 | start sector (× 512 = data offset, usually 0x1000) |
| 0x0A | data length in sectors |
| 0x12 | data blocks |
| 0x16 | data block size |
| 0x1A | hash algorithm (ASCII, e.g. `sha256`) |
| 0x2A | hash block size |
| 0x2E | salt (64 hex chars) |
| 0x6F | root digest (64 hex chars) |
| 0xB0 | RSA signature |

`data_length == data_blocks * data_block_size`; the hash tree follows the data.
`image.nfsb` exposes the data range as `filesystem.sqsh`; the core `fs.squashfs`
plugin reads the inner SquashFS (LZO supported). The verity tree and signature are
not verified.

## Read-only

The container/component MD5 is not a signature; the real secure-boot boundary is
the NFSB RSA/SHA-256 layer. Nothing is re-encrypted or re-signed here.
