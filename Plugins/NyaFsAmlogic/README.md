# NyaFsAmlogic

Amlogic firmware containers used by TV boxes and single-board computers
(S805/S905, USB Burning Tool, SD-card burn images).

Two burn-image variants are recognized: the classic `0xEDB1F006` header
(Armbian/SD burn) and the `0xA56279FC` "encrypted package" header
(`aml_upgrade_package_enc.img`, more items, boot/recovery Android images,
plain + `_ENC` blobs).

## Plugins

- `image.amlogic-burn` (aliases `burn`, `aml-burn`, `aml-sdc-burn`,
  `amlogic-sd`) — `*.burn.img` images produced by the Amlogic USB Burning Tool
  (`aml_sdc_burn`). Header `0xEDB1F006`, 12-byte items starting at `0x40` with a
  0x240-byte record (command/target names, offset, size). Partition items are
  exposed by target name (`bootloader`, `resource`, `boot`, `rootfs`); verify
  items as `*.verify`; `ini`/`conf` as `*.ini`/`*.conf`.
- `image.amlogic-res` (aliases `aml-res`, `amlogic-resource`) — `AML_RES!`
  resource image (`logo.img` and the `resource` item). Each entry (`bootup`,
  `bootup_720`, ...) is exposed as a child.

Read-only. Verified on an Armbian OneCloud (S805) burn image: `boot` is an
Android sparse FAT partition, `rootfs` an Android sparse ext4 partition, and
`resource` an `AML_RES!` logo image.

## Usage

```
inspect onecloud.burn.img
load.sub onecloud.burn.img rootfs
ls /
export rootfs

inspect onecloud.burn.img resource
```

An `.img.xz` wrapper is handled by the normal XZ compressor plugin; the
burn image is detected after decompression.

## Notes

- `boot`/`rootfs` are sparse images; the `NyaFsAndroid` sparse plugin must be
  installed to expand them.
- Very large sparse partitions are expanded in memory; images above 2 GiB are
  recognized but not expanded.

See `FORMAT.md`.

## Samples

- Armbian OneCloud (S805) SD burn image (armbian.com archives) and the AM1130 encrypted vendor package; corpus `private/vendor-raw/amlogic-burn-test.img`. Tests: `AmlogicBurnTests`.
