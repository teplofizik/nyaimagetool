# NyaFsAvb

Android Verified Boot 2.0 vbmeta reader (`image.avb`, aliases `avb`,
`vbmeta`, `android-vbmeta`).

A vbmeta image starts with `AVB0` and consists of three blocks:

| Block | Content |
|---|---|
| header | 256 bytes, big-endian fields |
| authentication | hash + signature |
| auxiliary | public key (and metadata) + descriptors |

The plugin reports the required libavb version, algorithm, rollback index and
location, flags, release string, hash/signature/public key sizes, and walks the
descriptors:

- `property` — free-form key/value pairs (Android build version, security patch);
- `hash` — whole-partition hash (`image_size`, algorithm, salt, digest, flags);
- `hashtree` — dm-verity parameters (`tree_offset/size`, block sizes, FEC,
  salt, root digest, flags);
- `kernel_cmdline` — flags and the appended command line;
- `chain_partition` — chained vbmeta partition name, rollback index location
  and the embedded public key.

Read-only. Signatures and hashes are reported, not verified or regenerated.
vbmeta images contain verification metadata, not the partitions themselves, so
the plugin has no child images.

Validated on a real 8 KiB `vbmeta.img` (AVB 1.0, `SHA256_RSA4096`, 3 chain,
6 property, 4 hash and 4 hashtree descriptors) and synthetic fixtures.

## Samples

- Real Android 11 vbmeta: `private/vendor-raw/vbmeta-small.img`; any AOSP factory image also contains vbmeta. Tests: `AvbTests`.
