# VHD, VDI, VMDK and VHDX virtual disks

`Plugins/NyaFsVmDisks` adds read-only virtual disk containers (VHD, VDI, VMDK,
VHDX). Like QCOW2 they expose the virtual raw disk as a lazy
`IRandomAccessStore` child (`disk`), so the normal pipeline detects the
partition table and filesystems inside.

```text
inspect vm.vhd | vm.vdi | vm.vmdk | vm.vhdx
load vm.vdi
ls /etc
extract vm.vmdk disk/partition1 out.ext4
```

## VHD (`image.vhd`, aliases `vhd`, `virtual-pc`, `hyper-v-vhd`, `vpc`)

- Microsoft Virtual PC / Hyper-V VHD (v1), fixed, dynamic and differencing disks;
- footer checksum and dynamic header checksum validated; dynamic header
  `cxsparse`, BAT block mapping with 512-byte block bitmaps;
- geometry/size follows QEMU/VPC rules (`win ` uses `current_size`, `vpc ` /
  `qemu` use CHS unless max geometry);
- differencing (`type=4`): `parent_name` is resolved relative to the child
  VHD, opened recursively (VHD parent or raw parent, up to 8 levels). For each
  allocated block the sector bitmap (LSB-first, one bit per 512-byte sector)
  selects child data or parent data; unallocated blocks fall back to the parent.
  Missing/unreadable parent gives `readable=false` with the reason;
- options: `type` (fixed/dynamic/differencing), `virtual-size`, `block-size`,
  `creator-app`, `uuid`, optional `parent`, `readable`.

## VDI (`image.vdi`, aliases `vdi`, `virtualbox`, `virtual-box`, `vbox-vdi`)

- VirtualBox VDI dynamic (`image_type=1`) and static/fixed (`image_type=2`);
- header at offset 0 (512 bytes, signature at 0x40), little-endian fields,
  block map (`offset_bmap`) pointing to data blocks relative to `offset_data`;
- unallocated (`0xFFFFFFFF`) and discarded (`0xFFFFFFFE`) blocks read as zeros;
- snapshot/differencing chains (non-zero link/parent UUID) are reported as
  metadata only;
- options: `type` (dynamic/static), `virtual-size`, `block-size`, `blocks`,
  `blocks-allocated`, `uuid`, `readable`.

## VMDK (`image.vmdk`, aliases `vmdk`, `vmware`, `vmware-vmdk`, `vmfs`)

- standalone sparse / streamOptimized `KDMV` files (version 1..3):
  - grain directory -> grain tables -> grains (`granularity * 512` bytes);
  - unallocated grains read zeros, `VMDK_GTE_ZEROED` (if zero-grain flag set)
    reads zeros;
  - streamOptimized compressed grains (`compressAlgorithm=1`, markers):
    `VmdkGrainMarker { u64 lba; u32 size; raw deflate data }`;
  - `gd_offset=0xffffffffffffffff` end-of-file directory footer is reported as
    unsupported (normal monolithic sparse and our compressed fixture use the
    header grain directory).
- descriptor `.vmdk` + separate extent files:
  - supports `FLAT`, `VMFS` (flat), `SPARSE`/`VMFSSPARSE` (sparse extents),
    and `ZERO` extents; multiple extents are concatenated into one virtual
    disk; `RDONLY`/`RW` access are accepted; relative file names are resolved
    next to the descriptor;
  - missing/truncated extent files or unsupported extent types are reported as
    metadata only.
- parent/backing snapshots: `parentFileNameHint="..."` from descriptor files or
  from embedded sparse descriptors is resolved relative to the image; parent
  can be VMDK (sparse/descriptor) or raw (up to 8 levels). Unallocated grains
  in sparse delta extents fall back to the parent at the same virtual offset;
  zero grains stay zero. Missing/unreadable parent gives `readable=false`;
- options: `kind` (`sparse`/`descriptor`), `virtual-size`, `extents`, sparse
  `version`, `grain-size`, `compression` (none/deflate), optional `parent-file`,
  `readable`.

## VHDX (`image.vhdx`, aliases `vhdx`, `hyper-v-vhdx`, `vhdx-file`)

- Hyper-V VHDX generation 2 dynamic and fixed images, file version 1;
- file identifier `vhdxfile`, both 4 KiB headers CRC-32C checked, highest
  sequence selected; both 64 KiB region tables tried;
- metadata region (`metadata`): file parameters, virtual disk size, page83
  UUID, logical/physical sector size (512 or 4096), optional parent locator
  (parent name parsed from `relative_path`/`parent_linkage`);
- BAT entries are 64-bit little-endian with state in low 3 bits and file offset
  in 1 MiB units (upper bits): NOT_PRESENT/UNDEFINED/ZERO/UNMAPPED read zeros,
  FULLY_PRESENT reads the payload block; chunk-interleaved bitmap entries are
  handled by the sector-block/chunk-ratio mapping (`chunk_ratio =
  2^23 * logical_sector_size / block_size`);
- logical sector size is passed to the disk parser as `SectorSizeHint` (4Kn
  VHDX works with MBR/GPT detection);
- differencing VHDX (`HAS_PARENT`) is detected with parent name and reported as
  metadata only (`readable=false`);
- options: `type` (dynamic/fixed), `virtual-size`, `block-size`,
  `logical-sector-size`, `physical-sector-size`, `version`, `uuid`, optional
  `parent`, `readable`.

## Not supported yet

`Plugins/NyaFsQcow2` provides the writable/convertible virtual format:
`store out.qcow2 all qcow2` converts a raw disk or any loaded VHD/VDI/VMDK/
VHDX/QCOW2 virtual disk to QCOW2, and `extract <virtual> disk out.raw` exports
the virtual raw disk. VHD/VDI/VMDK/VHDX themselves remain read-only (see
`docs/qcow2.md`).
- VMDK grain directory footer, VMFSSPARSE/SESPARSE extents, more than one file
  for a single descriptor sparse extent.
- VHDX differencing/sector-bitmap disks, VHDX log replay (clean/unmounted
  images only), VDI snapshots with parent resolution (reported metadata only).
- Password-protected/encrypted VHD/VDI/VMDK variants.

## Verification

- `NyaFsTests/VmDiskTests.cs`:
  - VHD fixed and dynamic fixtures: direct store reads (MBR, partition data
    hash, sparse tail zeros), metadata options, `load`/`extract` of the
    partition byte-for-byte (SHA-256) and `ImageInspector` paths;
  - VDI dynamic and static fixtures: same checks + block accounting metadata;
  - VMDK flat descriptor with separate flat file + ZERO extent, monolithic
    sparse uncompressed and streamOptimized compressed grains: same checks;
  - VHDX dynamic/fixed direct reads, metadata options and full `load`/`extract`
    pipeline;
  - VHD differencing overlay (child block bitmap + parent fallback, marker from
    child, missing parent metadata only) and VMDK parent hint overlay
    (descriptor + sparse delta extent with unallocated grains falling back to
    the parent, missing parent metadata only);
  - unsupported metadata: VHD differencing without parent, VDI snapshot link
    UUID and VHDX differencing give `readable=false` and no `disk` child.
- Fixtures in `NyaFsTests/Fixtures/vmdisks/` are generated by an independent
  Python writer `tools/make_vmdisks_fixture.py` from a small raw MBR disk.
