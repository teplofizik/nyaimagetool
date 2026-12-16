# NyaFsQcow2

Read-only QEMU/KVM QCOW2 virtual disk container (`image.qcow2`, aliases
`qcow2`, `qcow`, `qemu-qcow2`; extensions `.qcow2`, `.qcow`).

The plugin parses the QCOW2 header and exposes the virtual raw disk as a lazy
`IRandomAccessStore` child (`disk`). The normal pipeline then detects the
partition table (MBR/GPT/etc.) and filesystems inside each partition:

```text
inspect F:/TEMP/vm.qcow2
load F:/TEMP/vm.qcow2
ls /etc
extract F:/TEMP/vm.qcow2 disk/partition1/etc/passwd F:/TEMP/passwd
```

Read operations go directly through the L1/L2 table and only decompress
needed clusters, so large sparse VM disks are not materialized.

Supported subset:

- QCOW2 versions 2 and 3;
- cluster sizes 512 bytes .. 2 MiB;
- standard allocated, unallocated, zero-flagged clusters;
- compressed clusters using raw deflate (version 2 default) or zstd
  (version 3 compression type 1);
- active L1 table (internal snapshots are reported via `snapshots` but not
  switched to; the active view is read).

Not supported yet (metadata is still shown, no child is exposed):

- backing files / differencing disks;
- AES/LUKS encrypted images;
- external data files;
- extended L2 entries (subclusters);
- raw external data and other unknown incompatible feature bits;
- writing QCOW2 images (use raw output / layout rebuild instead).
