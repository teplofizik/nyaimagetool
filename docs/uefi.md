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
- UEFI capsules are handled by the separate capsule plugin below; NVRAM
  variable records embedded as raw FFS files inside an FV remain `raw.bin`
  (standalone NVAR stores are handled by `fs.uefi-nvram`, below);
- Intel flash descriptors and ME regions are not parsed (extract the FV
  first);
- writing a firmware volume is not implemented.

## UEFI NVRAM variable stores (`fs.uefi-nvram`)

`NyaFsUefiNvarPlugin` (`fs.uefi-nvram`, format `uefi-nvram`, aliases
`uefi-nvram`, `uefi-nvar`, `nvar`, `nvram`, `vars`, `uefi-vars`,
`variable-store`, `uefi-variable-store`; extensions `.nvar`, `.nvram`, `.vars`,
`.fd`) is a **read-only** filesystem-style view of a raw NVAR variable store
(no store header). It detects an image starting with an `NVAR` record and
parses sequential records until the first non-`NVAR`/invalid tail (reported as
free space). Code: `Plugins/NyaFsUefi/UefiNvar{Image,Reader}.cs` and
`NyaFsUefiNvarPlugin.cs`.

Each record (little-endian) has a 10-byte header: `NVAR` signature, `TotalSize`
u16 (including header), 3 reserved bytes, 1 attributes byte. Attribute bits
follow uefi-firmware-parser naming:

| Bit | Name | Meaning |
| --- | --- | --- |
| `0x01` | RT | runtime access (reported, not interpreted) |
| `0x02` | DESC_ASCII | name is NUL-terminated ASCII bytes |
| `0x04` | GUID | 16-byte vendor GUID follows the header (else one reserved byte is skipped) |
| `0x08` | DATA | data-only record: no name, data starts immediately |
| `0x10` | EXTHDR | extended header flag (reported only) |
| `0x20` | HER | reported only |
| `0x40` | AUTHWD | reported only |
| `0x80` | VLD | valid flag (reported through `Variable.IsValid`) |

After the optional GUID (and skipped byte when no GUID), normal records have a
NUL-terminated name: ASCII (one NUL byte) for `DESC_ASCII`, otherwise UTF-16LE
with an even-offset `00 00` terminator. File data is the remaining bytes up to
`TotalSize`; it can be empty. Data-only records have no name and keep the
remaining bytes as data. Malformed/truncated records stop parsing and mark the
reader incomplete; a store with no valid variable is not detected.

Tree mapping: root contains one directory per vendor GUID (lowercase canonical
UUID like `8be4df61-93ca-11d2-aa0d-00e098032b8c`) or `no-guid` when the GUID bit
is absent; variable data files are `/<guid>/<name>` with content equal to the
variable bytes. Names are sanitized (`/`, `\\`, controls become `_`; duplicates
get `~2`, `~3`, ...); data-only records become `/<guid>/data_<index>.bin`
(unnamed/non-decodable records fall back to `var_<index>.bin`). All files are
mode 0644 and directories/root 0755 for compatibility with the FV view; no
timestamps or symlinks. Raw attributes, offsets, `TotalSize`, GUID bytes, name
encoding and parse offsets are exposed via `UefiNvarImage.Variables` for API
users/tests.

Limits: read-only, no writer; EVSA/authenticated variable stores, VSS and
express/log formats are not parsed; attributes are inspected only for
layout/name parsing and validity flag; trailing bytes after the last valid
record are free space and are not required to be erased.

Verification: `NyaFsTests/Fixtures/uefi/uefi-nvram.fd.gz` (231 B gzip, 4096 B
raw) is generated by `tools/make_uefi_nvram_fixture.py` and contains 6 records:
`EFI_GLOBAL` `BootOrder` (UTF-16LE, 4 data bytes), `SetupMode` (ASCII name,
1 byte), empty-data `Lang`, Apple boot GUID `BootOrder` (`SECOND`), a data-only
record under `11111111-2222-3333-4444-555555555555` (`DATA-ONLY-RECORD`) and a
no-GUID `NoGuidVar` (`NO-GUID`), totaling 255 bytes followed by 3841 bytes of
`FF`. The independent Python `uefi-firmware-parser` `NVARVariableStore` (with
its optional native compressor stub) parses 6 variables, reports the same free
space all-FF and matching data SHA-256/attributes/GUIDs. `NyaFsTests/UefiNvarTests.cs`
(3 tests) covers the image model, reader tree, CLI/universal-FS load and
malformed/truncated records.

## UEFI capsules (`image.uefi-capsule`)

`NyaFsUefiCapsulePlugin` (`image.uefi-capsule`, aliases `uefi-capsule`,
`efi-capsule`, `capsule`, `cap`; extensions `.cap`, `.scap`) parses
`EFI_CAPSULE_HEADER` containers (`CapsuleGuid`, `HeaderSize`, `Flags`,
`CapsuleImageSize`) and exposes their contents as lazy child windows:

- **FMP capsule** (`6dcbd5ed-e82d-4c44-bda1-7194199ad92a`): parses the FMP
  header (`Version`, `EmbeddedDriverCount`, `PayloadItemCount`, relative item
  offset table). Embedded drivers become `driver_N.bin`; payload items become
  `image_<index>_<type-guid>.bin`. Payload image header version 3 fields
  (`UpdateImageSize`, `UpdateVendorCodeSize`, `UpdateHardwareInstance`,
  `ImageCapsuleSupport`) are validated. Authentication wrappers
  (`CAPSULE_SUPPORT_AUTHENTICATION`, MonotonicCount + PKCS#7 WIN_CERTIFICATE)
  are detected and stripped, then an `MSS1` FMP payload header is stripped and
  its `FwVersion`/`LowestSupportedVersion` reported. The remaining image bytes
  are exposed (a nested UEFI Firmware Volume is detected by `fs.uefi-fv`).
  Vendor code size is reported; embedded drivers and payloads are lazy windows.
- **Windows UX display capsule** (`3b8c8162-188c-46a4-aec9-be43f1d65697`):
  parses the 16-byte `DISPLAY_DISPLAY_PAYLOAD` (`Version`, `ImageType`, `Mode`,
  `OffsetX`, `OffsetY`) and exposes the image as `display.bmp`.
- **Generic capsule** (`3b6686bd-0d76-4030-b70e-b5519e2fc5a0`, and any other
  GUID when loaded via explicit format/extension): exposes the body after
  `HeaderSize` as `payload`.

`inspect` reports `type` (`fmp`/`ux`/`generic`), `capsule-guid`, `header-size`,
`flags`, `image-size`, FMP counters/`itemN` metadata or UX display fields.
Header size 28 and 32 (EDK2 GenerateCapsule style) are both accepted. The
plugin is read-only; capsule signatures/authentication are reported/skipped but
not verified, and unsupported older FMP image header versions fall back to a
raw `payload_N.raw` child. Capsule files are parsed up to 256 MiB.

### Capsule verification

- `NyaFsTests/UefiCapsuleTests.cs` and fixtures
  `NyaFsTests/Fixtures/ueficapsule/` generated by
  `tools/make_uefi_capsule_fixture.py`:
  - `fmp-capsule.cap.gz`: 1 embedded driver, payload item 1 wrapped in
    authentication + `MSS1` + nested 2-volume UEFI FV fixture (8 files),
    payload item 2 plain 2nd image; checks all fields, child windows, plugin
    options, nested `fs.uefi-fv` detection by `ImageInspector`;
  - `ux-capsule.cap.gz`: display fields and `display.bmp` child;
  - `generic-capsule.cap.gz`: 28-byte header, flags and `payload` child;
  - malformed capsule header rejected.
- `NyaFsTests/UefiTests.cs`: FV/FFS/sections tests and optional real OVMF sample.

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
