# NyaFsPhilipsTitan

Philips TV firmware running **Titan OS** on the Novatek **NT72690** platform.

Reference: https://github.com/abbguslof/philips-titanos-tools
(`docs/research/03-firmware-container-timg-pimg-nfsb.md`, `tools/firmware/parse_timg.py`,
`tools/nfsb_verity.py`).

## Plugins

- `image.timg` (aliases `philips`, `titan`, `novatek`) — `TIMG` / `TIMGPKGVER40`
  update packages. Components are exposed as lazy children:
  - classic `TIMG`: `PIMG` headers are 0x488 bytes, `enc=gzip` payloads are ordinary
    gzip; the normal compressor detection unwraps them;
  - `TIMGPKGVER40`: `PIMG` headers are 0x460 bytes and the payloads are
    vendor-encrypted (keys are not available), so they are exposed as stored.
- `image.nfsb` (alias `novatek-nfsb`) — Novatek NFSB secure-filesystem wrapper.
  Drops the 0x1000-byte header and exposes the inner `filesystem.sqsh`
  (SquashFS 4.0, usually LZO). The dm-verity/RSA layer is not verified.

Read-only. The NFSB SHA-256/dm-verity layer and the VER40 encryption are not
bypassed or rebuilt.

## Usage

```
inspect PH_2K25_ALL_EU_NT72690_TPN256E_V056.002.236.191_upgrade.pkg
load.sub PH_..._upgrade.pkg fs0
load.sub PH_..._upgrade.pkg fs0/filesystem.sqsh
export extracted
```

For a classic package the chain is:

```
TIMG
└── fs0 (gzip)
    └── NFSB
        └── filesystem.sqsh (SquashFS 4.0 LZO)
```

VER40 components (`vertbl`, `xboot`, `kernel`, `fs`, `ap`, ...) are listed with
their target partitions but remain encrypted.

## Reference

- https://github.com/abbguslof/philips-titanos-tools
- https://github.com/theubusu/unixtract (VER40 decryption; not included here)

See `FORMAT.md`.

## Samples

- Real TV package: Philips `PH_2K25_ALL_EU_NT72690_..._upgrade.pkg` (vendor support). Format reference: https://github.com/abbguslof/philips-titanos-tools. Tests: `PhilipsTitanTests`.
