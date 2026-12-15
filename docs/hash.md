# Hashing and verification

`hash` computes SHA-256 (default), SHA-1 or MD5 over local files, image files
and files inside a loaded filesystem.  The output is compatible with
`sha256sum`-style manifests.

## Syntax

```
hash <path> [algorithm]          # local file or directory tree
hash fs <path> [algorithm]       # file/directory inside the loaded filesystem
hash verify <manifest>           # verify local files
hash fs verify <manifest>        # verify files inside the loaded filesystem
```

Algorithms: `sha256` (default), `sha1`, `md5` (case-insensitive, `sha-256`/`sha-1`
also accepted).  `hash verify` infers the algorithm from the hash length
(32 = MD5, 40 = SHA-1, 64 = SHA-256).

## Examples

```text
hash rootfs.sqfs
hash rootfs.sqfs md5

load rootfs.sqfs
hash fs /etc/passwd
hash fs /etc
```

Directory hashing walks regular files recursively (sorted) and prints one
`<hex>  <path>` line per file; filesystem paths are absolute (`/etc/passwd`),
local paths are relative to the directory passed on the command line.

## inspect / ls

`inspect` and `ls` can show hashes without a separate export:

```text
inspect rootfs.sqfs --hash        # sha256 for the image and every sub-image
inspect rootfs.sqfs --hash=md5
inspect rootfs.sqfs --sha256

load rootfs.sqfs
ls --hash                         # sha256 of the files in the current directory
ls --hash=sha1 /etc
```

For `inspect` the hash is printed for every node that still has its raw bytes
(opt-in, because hashing all sub-images of a large firmware adds a full pass).
For `ls` regular files and symlink targets are hashed; directories are not.

## Verification

Create a manifest next to the extracted tree:

```text
071eb1fb7f49f682b4fe972d389048cca97992d25b232504236ed1e153c29a3a  data.bin
```

Then:

```text
hash verify manifest.txt
data.bin: OK
hash: 1 OK, 0 failed, 0 missing
```

`hash fs verify` uses the same manifest format but resolves paths inside the
loaded filesystem (`/etc/passwd`, absolute or relative to `/`).  The command
returns an error status if any file is missing or its hash does not match.

## Notes

- Local files are streamed in 1 MiB chunks, so multi-gigabyte images are fine.
- Symlinks inside a filesystem are hashed by their target string (they have no
  stored file content).
- The source image is never modified; `store` still passes an untouched image
  through byte for byte.
