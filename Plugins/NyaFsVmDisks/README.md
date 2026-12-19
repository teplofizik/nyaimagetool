# NyaFsVmDisks

Read-only VM virtual disk containers:

- `image.vhd` (`vhd`, `virtual-pc`, `hyper-v-vhd`, `vpc`) - fixed/dynamic VHD
  and differencing parent chains;
- `image.vdi` (`vdi`, `virtualbox`, `virtual-box`, `vbox-vdi`) - dynamic/static VDI;
- `image.vmdk` (`vmdk`, `vmware`, `vmware-vmdk`, `vmfs`) - sparse/streamOptimized
  `KDMV`, FLAT/SPARSE/ZERO descriptor extents and parent snapshots;
- `image.vhdx` (`vhdx`, `hyper-v-vhdx`, `vhdx-file`) - dynamic/fixed VHDX Gen2
  (512/4096-byte logical sectors).

Each plugin exposes the virtual raw disk as a lazy `IRandomAccessStore` child
named `disk`; the normal pipeline then detects the partition table and
filesystems inside. To write/convert virtual disks, use `extract <virtual> disk
<out.raw>` for raw export or `load <virtual>` + `store <out.qcow2> all qcow2`
(provided by `NyaFsQcow2`) for QCOW2 output. VHD/VDI/VMDK/VHDX writers are not
implemented. See `docs/vmdisks.md` for details and limitations.
