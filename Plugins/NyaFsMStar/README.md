# NyaFsMStar

Reader for 70mai/MStar "PackTime" dashcam firmware (for example the 70mai
A800S `FW_DR2800.bin`).

`image.packtime` (aliases `packtime`, `mstar-pack`, `70mai-fw`,
`70mai-firmware`, `sd-upgrade`):

- detects `#PackTime <YYYYMMDDhhmmss>,<storage>` at offset 0 and the
  `% <- this is end of script symbol` script end marker;
- parses `# File Partition: <name>` blocks and their
  `fatload ... $(SdUpgradeImage) <size> <offset>` lines (70mai writes size
  before offset) to locate raw partitions;
- exposes the script as `script.txt` and each partition as a lazy child
  (`cis.bin`, `ipl.bin`, `ipl_cust.bin`, `uboot.bin`, `kernel.bin`,
  `rootfs.bin`, `misc.bin`, `customer.bin`, `edog.bin`, `miservice.bin`);
- identifies payload kinds (MStar CIS `MSTARSEMIUSFDCIS`, uImage, gzip
  initramfs, SquashFS, raw UBIFS `0x06101831`) and reads the trailing
  `12345678#PackTime ... MYMD5=... FILE_SIZE=...` footer metadata.

Read-only; nested detection handles uImage / gzip cpio / SquashFS / UBIFS
payloads normally. See `docs/dashcams.md`.
