# QCOW2 virtual disks (QEMU/KVM)

`image.qcow2` (aliases `qcow2`, `qcow`, `qemu-qcow2`; extensions `.qcow2`,
`.qcow`) reads and writes QEMU/KVM virtual disks through the plugin
`NyaFsQcow2`.

The plugin parses the QCOW2 header and exposes the virtual raw disk as a lazy
`IRandomAccessStore` child named `disk`. The normal pipeline then detects the
disk table (MBR/GPT/APM/BSD/Sun/SGI/Amiga/Atari/PC-98/AIX) and filesystems
inside partitions, exactly like a raw disk image:

```text
inspect vm.qcow2
load vm.qcow2
ls /etc
extract vm.qcow2 disk/partition1 out.ext4
```

Reads go through the active L1/L2 table and only decompress the requested
clusters, so sparse/large virtual disks are not materialized.

## Writing QCOW2 / exporting virtual disks

`store out.qcow2 all qcow2` writes a raw disk as QCOW2 version 3 by default.
The source can be:

- a loaded raw disk (`load disk.img`, or a modified raw disk): the same disk
  layout is written, including partition table and data changes;
- a built `disk` layout (`build`/`mkimage` style plan): the plan root is built
  and encoded;
- any loaded virtual disk that exposes the `disk` child (VHD, VDI, VMDK, VHDX
  or QCOW2): the virtual raw disk is materialized and converted to QCOW2.

```text
# raw disk -> qcow2 (compressed)
load disk.raw
set container qcow2.compression zstd
set container qcow2.cluster-size 65536
store disk.qcow2 all qcow2

# virtual disk -> raw / qcow2 export
extract vm.vmdk disk vm.raw
load vm.vhd
store vm.qcow2 all qcow2
```

Writer options (`set container qcow2.<option> <value>`):

- `version` - `3` (default) or `2`; zstd requires version 3;
- `compression` - `none` (default), `deflate` (raw RFC 1951 deflate) or
  `zstd` (version 3 compression type 1); only clusters that become strictly
  smaller than one cluster are stored compressed;
- `cluster-size` - power of two from `512` to `2097152` bytes, default `65536`.

The writer emits valid L1/L2 tables, a refcount table and refcount blocks
(every allocated cluster has refcount 1), the L1/L2 copied flags, zero-flagged
unallocated clusters (v3) and unallocated clusters (v2). Compressed clusters
are placed at cluster boundaries so each occupies its own refcount-1 host
cluster; this is slightly larger than QEMU's sector packing but keeps the
descriptor/refcount accounting simple. Output is capped at 2 GiB by the
`byte[]` builder. Backing files, snapshots, encryption, extended L2 and
external data files are not written.

## Supported reads

- QCOW2 version 2 and 3;
- cluster sizes 512 bytes .. 2 MiB;
- standard allocated clusters, unallocated clusters and zero-flagged clusters
  (bit 0 of the standard L2 entry);
- compressed clusters:
  - version 2 default: raw deflate (RFC 1951, no zlib header);
  - version 3 compression type 1: zstd;
- extended L2 entries / subclusters (`incompatible_features` bit 4,
  `extended-l2=true` option): 32 subclusters per cluster with allocated and
  zero bitmaps; allocated subclusters read the host cluster, zero bitmaps
  return zeros, unallocated subclusters fall back to the backing file;
- backing files / differencing disks: the backing name is resolved relative to
  the image file; raw and QCOW2 backing files are supported recursively (up to
  8 levels). Unallocated clusters/subclusters are read from the backing file
  (zero flags override it); internal snapshots are not switched to (the active
  view is exposed) and are reported as `snapshots=N` in `inspect`.

`inspect` shows metadata options: `version`, `cluster-size`, `virtual-size`,
`compression-type`, optional `extended-l2`, `snapshots`, `backing-file`,
`encryption`, `dirty`, `readable` and `unsupported` reason. Missing or
unreadable backing files are reported as `readable=false` with the reason and
no `disk` child.

## Not supported for reads yet

If any of these is present the image is still detected and metadata is
reported, but no `disk` child is exposed:

- AES or LUKS encrypted QCOW2 (`encryption=...`);
- external data files (`incompatible_features` bit 2);
- corrupt images (bit 1) and unknown incompatible feature bits.

## Verification

- `NyaFsTests/Qcow2Tests.cs`:
  - v2 MBR + ext4 fixture with raw-deflate compressed, standard and
    unallocated clusters: direct store/cluster reads, plugin metadata,
    `load` of ext4 contents, `extract` of the whole partition byte-for-byte
    against the original ext4 fixture, and `ImageInspector` paths;
  - v3 GPT + ext4 fixture with zstd compressed, zero-flagged, standard and
    unallocated clusters: GPT header via the virtual store, zero cluster read,
    `load` and partition extraction hash;
  - extended L2 subclusters (32 per cluster, allocated/zero bitmaps) with full
    ext4 partition extraction hash;
  - backing file overlay: modified cluster from overlay, zero flag overriding
    the base, unchanged clusters served from the compressed base backing,
    missing backing metadata-only;
  - unsupported metadata (encryption, corrupt flag, unknown incompatible bits,
    missing backing file, snapshot metadata) without exposing children.
- `NyaFsTests/Qcow2WriterTests.cs`:
  - version 3 (none/deflate/zstd) and version 2 (none/deflate) matrix at
    different cluster sizes: build a raw GPT disk layout, write QCOW2, parse it
    back with the reader, extract the whole virtual raw disk and compare
    byte-for-byte; compressed outputs are smaller than the raw disk;
  - load a VHD dynamic fixture, convert it with `store ... all qcow2`, extract
    both the raw source and converted QCOW2 raw disk and compare SHA-256;
  - zstd + version 2 is rejected without creating an output file.
- Fixtures `NyaFsTests/Fixtures/qcow2/` (`qcow2-v2-mbr-ext4`, `qcow2-v3-gpt-ext4-zstd`,
  `qcow2-v3-extended-l2-mbr-ext4`, `qcow2-backing-base`, `qcow2-backing-overlay`)
  are generated by an independent Python writer (`tools/make_qcow2_fixture.py`)
  from the ext4 default profile fixture.
