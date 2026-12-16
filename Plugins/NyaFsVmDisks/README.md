# NyaFsVmDisks

Read-only VM virtual disk containers:

- `image.vhd` (`vhd`, `virtual-pc`, `hyper-v-vhd`, `vpc`) - fixed/dynamic VHD;
- `image.vdi` (`vdi`, `virtualbox`, `virtual-box`, `vbox-vdi`) - dynamic/static VDI;
- `image.vmdk` (`vmdk`, `vmware`, `vmware-vmdk`, `vmfs`) - sparse/streamOptimized
  `KDMV` and FLAT/SPARSE/ZERO descriptor extents.

Each plugin exposes the virtual raw disk as a lazy `IRandomAccessStore` child
named `disk`; the normal pipeline then detects the partition table and
filesystems inside. See `docs/vmdisks.md` for details and limitations.
