# Documentation

Start here:

- [release-1.5.0.md](release-1.5.0.md) - what is new in NyaImageTool 1.5.0
  (NyaFs 1.34.0): Avalonia GUI, file properties, format plugins
- [gui.md](gui.md) - desktop GUI: features, shortcuts, architecture, services and limits
- [gui-android.md](gui-android.md) - Android MAUI GUI: phone UX, memory budget, SAF, services and TFTP port 6969
- [release-1.4.0.md](release-1.4.0.md) - what is new in NyaImageTool 1.4.0
  (NyaFs 1.27.0), upgrade notes, limitations
- [release-1.1.0.md](release-1.1.0.md) - what is new, upgrade notes, limitations
- [BUILDING.md](BUILDING.md) - build, test and publish
- [manual-testing.md](manual-testing.md) - live testing checklist

Verification:

- [hash.md](hash.md) - `hash`/`hash verify` for images, files and rootfs contents
- [remove.md](remove.md) - `remove` for host-side cleanup of test artefacts
- [analyze.md](analyze.md) - `inspect --analyze` (entropy/strings/magic)
- [oracles.md](oracles.md) - generate reference images and verify them with external tools (fsck, mount, TSK, debugfs)
- [testing.md](testing.md) - test data policy: fixtures vs external corpus, package smoke checks, CI split
- [hardlinks.md](hardlinks.md) - hardlink identity in the universal model (ext2/3/4, XFS, UFS1/2, ReiserFS, GFS2, OCFS2, JFS, Btrfs, NTFS, APFS, HFS+)

Declarative builds:

- [cli.md](cli.md) - build, mkimage, layout export|validate, store
- [build_plan.md](build_plan.md) - layout schema, `build`/`mkimage`/`layout`,
  NAND, disk, filesystem, UBI and ISO examples
- [fs_plugin.md](fs_plugin.md) - filesystem plugin contract, options and size rules
- [plugins.md](plugins.md) - plugin architecture and registration
- [loading_examples.md](loading_examples.md) - `load`/`inspect` examples

Formats:

- [disk.md](disk.md) - raw disk partition tables (MBR/GPT/APM/BSD/Sun/SGI/Amiga)
- [qcow2.md](qcow2.md) - QCOW2 virtual disks (read/write, v2/v3, compressed/zero clusters, extended L2, backing files, raw/virtual conversion)
- [vmdisks.md](vmdisks.md) - VHD/VDI/VMDK/VHDX virtual disks (fixed/dynamic/sparse, descriptors, parent chains)
- [androiddat.md](androiddat.md) - Android block OTA data (`system.new.dat.br` + `system.transfer.list`) and OTA ZIP synthetic system.img entries
- [uefi.md](uefi.md) - UEFI firmware volumes / FFS / sections (LZMA, embedded FVs) and capsules (FMP/UX/generic)
- [stm32.md](stm32.md) - STM32MP `stm32image` V1/V2 boot images (`mkimage`)
- [uboot-images.md](uboot-images.md) - i.MX, Marvell KWB, SoCFPGA, OMAP and TI Keystone GP `mkimage` boot images
- [router-firmware.md](router-firmware.md) - TP-Link safeloader, Buffalo, DrayTek DrayBoot, Netgear/Sercomm ZIP, D-Link HONEYBEE/SEAMA, generic uImage+rootfs, Tenda AC15/AC10, Totolink `.web`, AVM `uimg`
- [ebook-readers.md](ebook-readers.md) - Amazon Kindle update packages (`SP01`/`FB0x`/`FC0x`), Kobo/Tolino update ZIP, Onyx Boox `update.upx`, PocketBook and Nook notes
- [goldshell.md](goldshell.md) - Goldshell miner `.cpb`/`.ius` firmware containers
- [cpu-firmware.md](cpu-firmware.md) - Raw (headerless) ARM/RISC-V/MIPS/PowerPC/AVR firmware detection
- [actions-firmware.md](actions-firmware.md) - Actions EZTool / LFI / FWU firmware for digital photo frames (Micca)
- [sdr.md](sdr.md) - SDR firmware: HackRF/Airspy/PlutoSDR DFU, FIT, Zynq, raw ARM
- [dashcams.md](dashcams.md) - Dashcam firmware: Novatek NVTPACK/CKSM (Viofo/70mai), BCL1, MStar PackTime
- [ambarella.md](ambarella.md) - Ambarella FwMod/AmbaSysFW firmware (AKASO Brave 8, SJCAM SJ8, ...) and H22 ROMFS
- [wearables.md](wearables.md) - Garmin GCD smartwatch firmware and ESP32 calendar/IoT images
- [imx8.md](imx8.md) - NXP i.MX8QM/QXP HAB boot containers (`image.imx8`) and i.MX8M `imx8mimage` IVT V3
- [iso9660.md](iso9660.md), [udf.md](udf.md), [ubifs.md](ubifs.md),
  [jffs2.md](jffs2.md), [yaffs2.md](yaffs2.md), [erofs.md](erofs.md),
  [exfat.md](exfat.md), [cimg.md](cimg.md), [jeefs.md](jeefs.md),
  [eefs.md](eefs.md), [eepromfs.md](eepromfs.md), [mjolnfs.md](mjolnfs.md), [osfs.md](osfs.md), [rt11.md](rt11.md), [v6.md](v6.md), [mfs.md](mfs.md), [xv6.md](xv6.md), [efs.md](efs.md), [sfs.md](sfs.md), [amiga-sfs.md](amiga-sfs.md), [redoxfs.md](redoxfs.md), [nilfs2.md](nilfs2.md), [hammer1.md](hammer1.md), [rofs.md](rofs.md), [sco-bfs.md](sco-bfs.md), [vmfs6.md](vmfs6.md), [nffs.md](nffs.md), [coffee.md](coffee.md), [nxffs.md](nxffs.md), [redfs.md](redfs.md), [mpfs-classic.md](mpfs-classic.md), [cromfs.md](cromfs.md), [rtcromfs.md](rtcromfs.md), [xipfs.md](xipfs.md), [mnemofs.md](mnemofs.md), [uffs.md](uffs.md), [hammer2.md](hammer2.md), [sfs161.md](sfs161.md), [btrfs.md](btrfs.md), [trdos.md](trdos.md), [dos33.md](dos33.md), [dfs.md](dfs.md), [adfs.md](adfs.md), [adfs-newmap.md](adfs-newmap.md), [qnx4.md](qnx4.md), [qnx6.md](qnx6.md), [qnxefs.md](qnxefs.md), [qnxetfs.md](qnxetfs.md), [hpfs.md](hpfs.md), [pfs3.md](pfs3.md), [sgi-efs.md](sgi-efs.md), [os9.md](os9.md), [amsdos.md](amsdos.md), [afs.md](afs.md), [kfs.md](kfs.md), [fossil.md](fossil.md), [ods1.md](ods1.md), [ods2.md](ods2.md), [ods5.md](ods5.md), [fatx.md](fatx.md), [andos.md](andos.md), [microdos.md](microdos.md), [nord.md](nord.md), [stfs.md](stfs.md), [mpfs2.md](mpfs2.md), [smartfs.md](smartfs.md), [jfs.md](jfs.md), [minix.md](minix.md), [hfs.md](hfs.md), [ntfs.md](ntfs.md), [xfs.md](xfs.md), [ext4.md](ext4.md), [hfsplus.md](hfsplus.md), [apfs.md](apfs.md), [reiserfs.md](reiserfs.md), [ufs.md](ufs.md), [gfs2.md](gfs2.md), [ocfs2.md](ocfs2.md), [bfs.md](bfs.md), [hpkg.md](hpkg.md)
- [keys.md](keys.md) - signing keys and KeyStore
- [old-phones.md](old-phones.md) - Sony Ericsson / Motorola / Nokia firmware research (samples and headers)
- [archive.md](archive.md) - `archive` command and registered archive formats
- [identity.md](identity.md) - users/groups inside filesystems

Remote access:

- [remote.md](remote.md), [nfs.md](nfs.md), [tftp.md](tftp.md)
