# AtheOS / Syllable AFS fixtures

| File | Uncompressed size | SHA-256 (uncompressed) | Origin |
|---|---|---|---|
| `afs-blank.img.gz` | 4,194,304 B | `97beb26c3050d2af7a2273937a66b1ac3104e684d43b7a9be2bf6b846f20e663` | Blank 4096-block AFS volume generated from the reference `afs_initialize` layout in [SyllableOS/Syllable](https://github.com/SyllableOS/Syllable) (`system/sys/kernel/fs/afs/afs.c`, GPL-2.0-or-later), 1024-byte blocks, 2048-block journal, bitmap at block 34, root/index/deleted inodes at blocks 2083/2084/2085. |
| `afs-sample.img.gz` | 4,194,304 B | `88345e047d5e1268149aef101818413014a5c9fb0491d901d0f6f0c4d202c126` | Populated 4096-block AFS volume written by `AfsWriter` (name `ORACLEAFS`): regular/empty/large files, nested directories, empty directory, symlinks (short and 300-byte target), FIFO, UTF-8 filename, SmallData and attribute-directory xattrs, root xattr. Extracted byte-for-byte with an independent userspace reader built from GRUB Legacy `fsys_afs.c` (`afsextract`). |

Both images use little-endian AFS1 (`0x41465331`) superblocks at byte
1024. They are used by `NyaFsTests/AfsTests.cs`; see `docs/afs.md` for format
details and verification results.
