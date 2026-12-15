# Keys and KeyStore

`NyaFs` keeps signing/encryption material in a user key store (`NyaFs.Keys`).
Profiles are addressed by id; a profile can hold an asymmetric key pair, a
public key, or a symmetric secret.

## Storage

`FileKeyStore` stores one `*.key` text file per profile:

- Windows: `%APPDATA%\NyaFs\keys`
- other platforms: `~/.config/nyafs/keys`

Private key material and symmetric secrets are protected before they reach the
disk (DPAPI on Windows). Public keys, certificates and fingerprints are stored
as-is. Loading a private key on a platform without a secure provider is
intentionally rejected.

## Commands

```text
keys list
keys use <profile>
keys remove <profile>

keys import <profile> <private.pem> [certificate.crt]
keys import-symmetric <profile> <secret.bin>
keys import-public <profile> <key-file> [format]

keys verify <profile> <data-file> <signature-file> [hash] [padding]
```

- `keys import` takes a private key and an optional certificate. The canonical
  public key and fingerprint are derived from the certificate when present, or
  from the private key itself (net8.0+; fits FIT signing). The private key is
  protected and used by writers.
- `keys import-public` accepts public material only and creates a
  `Usage=Verify` profile.
- `keys verify` checks a detached signature over the whole data file. `hash` is
  `sha1|sha256|sha384|sha512` (default `sha256`), `padding` is `pkcs1` or
  `pss` (default from the profile, otherwise PKCS#1 v1.5).

## Public key formats

`keys import-public` understands the following encodings (auto-detected by
default):

| Format | Content |
|---|---|
| `pem` | `BEGIN PUBLIC KEY`, `BEGIN RSA PUBLIC KEY`, `BEGIN CERTIFICATE` |
| `der` / `spki` | DER SubjectPublicKeyInfo (`PUBLIC KEY`) |
| `pkcs1` | DER `RSAPublicKey` (`RSA PUBLIC KEY`) |
| `publickeyblob` | Windows `PUBLICKEYBLOB` (`RSA1` magic, vendor blobs) |
| `hw` | secure-boot blob: `nwords | n0inv | N | RR | E` |

Base64 text of any binary form is decoded automatically, so raw
`*.b64`-style files can be imported directly. Fingerprints are SHA-256 over the
canonical SubjectPublicKeyInfo, independent of the input encoding.

The hardware blob is the format used by vendor U-Boot secure boot (FIT
`rsa,n0-inverse`/`rsa,r-squared`). `NyaFs` writes this shape for FIT control
DTBs and can read it back for detached signature verification.

## Examples

```text
keys import-public vendor-key "F:\TEMP\vendor_key.b64"
keys verify vendor-key "F:\TEMP\payload.bin" "F:\TEMP\payload.sig" sha256 pss

keys import-public boot-key "F:\TEMP\boot.hw" hw
keys import-public router-key "F:\TEMP\router.spki.der" spki
```

## Plugins

Security-aware plugins read profiles from the active key store or from
`plugins/keys/<vendor>/` next to the executable. FIT signing (`store ... fit`)
uses the selected/active profile for its private key; `sign`, `sign-algo` and
`sign-key-name` options control the output.

Unmodified signed firmware still round-trips byte-for-byte. Writers that cannot
recreate a vendor signature refuse to rebuild a modified image.
