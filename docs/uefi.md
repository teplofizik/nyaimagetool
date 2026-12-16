# UEFI firmware volumes / FFS / sections

`fs.uefi-fv` (aliases `uefi`, `uefi-fv`, `uefi-firmware`, `fv`, `ffs`,
`firmware-volume`, `uefi-volume`) in `Plugins/NyaFsUefi` is a read-only
filesystem-style view of UEFI PI Firmware Volumes (FV), FFS files and sections.

```text
inspect firmware.fd
load firmware.fd
ls /
ls /fv0
```

The plugin scans the input for valid firmware volume headers (`_FVH` at
`+0x28`, header checksum, block map and bounds verified). Volumes are exposed
as `/` for a single volume, or `/fv0`, `/fv1`, ... for multiple volumes. Every
active FFS file becomes a directory named by its `USER_INTERFACE` section
(sanitized), or by its file GUID when no UI name is present. Leaf sections are
files inside that directory.

## Supported

- FV header: `_FVH`, header checksum, block map, revision 1/2, extended header
  name (`ExtHeaderOffset`), multiple volumes in one image (including OVMF-style
  volumes);
- FFS files: FFS2 24-byte header and FFS3 large files (attribute `0x01`, 64-bit
  extended size, 32-byte header); pad files (`0xF0`) are skipped; raw files
  (`0x01`) become `raw.bin`;
- sections:
  - leaf sections: `PE32` (`pe32.efi`), `PIC`, `TE` (`te.efi`), dependency
    expressions (`depex`), `VERSION` (`version.ver`), `USER_INTERFACE` (`ui.ui`),
    `COMPATIBILITY16`, `FREEFORM_SUBTYPE_GUID` (GUID in the file name),
    `RAW` (`raw.bin`), unknown types (`section_XX.bin`);
  - `COMPRESSION` (`0x01`): compression type 0 (uncompressed) is expanded
    recursively; Tiano/EFI (type 1/2) is reported as unsupported and its raw
    compressed payload is kept as `compressed_tiano.bin`;
  - `GUID_DEFINED` (`0x02`): LZMA (`ee4e5898-...`, LZMA-alone 13-byte header
    with real uncompressed size) is decompressed and its inner sections are
    expanded; Tiano (`a31280ad-...`) is reported unsupported with the raw
    payload; unknown GUID sections are tried as nested sections/FV images and
    otherwise kept opaque (`guided_<guid>.bin`);
  - `FIRMWARE_VOLUME_IMAGE` (`0x17`): embedded firmware volumes are parsed
    recursively into a `firmware_volume` subdirectory;
  - sections inside uncompressed/LZMA expanded streams can provide the file UI
    name and are listed as files.

## Limits / not supported

- input image size and maximum decompressed stream size: 128 MiB;
- FFS files with GUIDs/large headers from corrupted free space are stopped; a
  checksum failure on an FV header makes that volume ignored;
- Tiano/EFI compression (`EFI_STANDARD_COMPRESSION`, guided Tiano) is not
  decoded; the raw payload is preserved and the image is marked incomplete;
- LZMA x86 BCJ (`LZMA_F86` guide GUID) is not decoded (opaque payload);
- UEFI capsules, NVRAM variable stores, Intel flash descriptors and ME regions
  are not parsed (extract the FV first);
- writing a firmware volume is not implemented.

## Verification

- `NyaFsTests/UefiTests.cs`:
  - `Fixtures/uefi/uefi-test.fd.gz` from `tools/make_uefi_fixture.py`
    (952 bytes, two FVs):
    - FFS2 driver (`PE32`, `UI`, `VERSION`, `DXE_DEPEX`, `RAW`), raw FFS file,
      uncompressed compression section with UI/raw, GUID LZMA section with
      UI/PE32/raw, embedded FV image section with nested FV, unsupported Tiano
      section;
    - FFS3 large file (32-byte header) with UI/raw;
    - checks `Read`/`ReadDir`, CLI `load` into the universal filesystem,
      `inspect`, corrupted FV header checksum rejection and garbage rejection;
  - optional real OVMF sample `private/vendor-raw/ovmf-code-x64.fd`
    (`theopolis/uefi-firmware-samples`): two volumes, 143 files, 548 sections,
    complete parse, nested `PeiCore/pe32.efi` starts with `MZ` and UI decode.
