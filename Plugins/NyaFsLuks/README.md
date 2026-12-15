# NyaFsLuks

Read-only LUKS1 container support (`image.luks`, aliases `luks`, `luks1`).

The plugin parses the on-disk LUKS1 header, resolves a passphrase, decrypts the
keyslot area (AES-XTS + AF splitter + PBKDF2-HMAC) and exposes the decrypted
payload (`rootfs`) as a lazy child; the normal pipeline then detects ext4,
SquashFS, etc.

## Usage

```text
inspect F:/TEMP/rootfs.fex          # metadata + uuid, key=missing/provided
```

With a one-off passphrase:

```powershell
$env:NYAIMAGETOOL_LUKS_PASSPHRASE = 'BC4...'
load F:/TEMP/rootfs.fex
ls /
extract F:/TEMP/rootfs.fex rootfs F:/TEMP/rootfs.ext4
```

With a key file (raw bytes, no trailing newline unless it is part of the passphrase):

```powershell
$env:NYAIMAGETOOL_LUKS_KEY_FILE = 'F:/TEMP/pass.bin'
```

With the KeyStore (uuid is printed by `inspect`):

```text
keys import-symmetric luks/829ef56c-dfff-45b7-b38a-0ba9e392bc5c pass.bin
load F:/TEMP/rootfs.fex
ls /
```

Or drop a raw key file at `plugins/keys/luks/<uuid>.key`.
The decrypted child is always named `rootfs`; the normal pipeline detects
ext4/SquashFS/etc.

## Passphrase resolution

No secret is embedded in the plugin. Candidates are tried in this order:

1. `NYAIMAGETOOL_LUKS_PASSPHRASE` (UTF-8 bytes, exact);
2. `NYAIMAGETOOL_LUKS_KEY_FILE` (raw file bytes);
3. KeyStore profile `luks/<uuid>` (symmetric secret; Windows DPAPI);
4. `plugins/keys/luks/<uuid>.key` / `.bin` (raw bytes) or `.txt` (one trailing CR/LF trimmed).

The UUID is printed by `inspect` even when the key is missing, so it can be used
as the KeyStore profile name:

```
keys import-symmetric luks/0e7e59b3-b940-42f6-b063-6cf710af95ff pass.bin
```

`pass.bin` must contain the exact passphrase bytes (no trailing newline unless it
is part of the passphrase).

## Unknown key

If no candidate unlocks the container, `load` still succeeds and reports the
LUKS header metadata (`uuid`, `cipher`, `mode`, `payload-offset`, `keyslots`,
`key=missing`). No children are exposed and `ls`/`extract` say that a passphrase
is required. After adding the key to the KeyStore/key directory, reload the image.

## Supported subset

- LUKS1, `aes-xts-plain64`, `sha1`/`sha256`/`sha512` PBKDF2/AF hash.
- 256/512-bit volume keys.
- Read-only; write is not implemented.
