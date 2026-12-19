# NyaImageTool 1.5.0

NyaImageTool 1.5.0 bundles `NyaFs` **1.34.0**, `NyaLZO` 1.0.4 and `NyaXZ` 1.0.4.
This release adds the cross-platform **Avalonia GUI** with a UI-independent action
layer, **file properties editing** (mode incl. suid/sgid/sticky, uid/gid, UTC
timestamps, xattrs) and the accumulated format/plugin work since 1.4.0.

## Highlights

### Desktop GUI (Avalonia 11, .NET 10)

Two new projects:

- `NyaImageTool.Ui.Core` — UI-agnostic workspace (`ImageWorkspace`), typed models,
  action catalog (`WorkspaceActions` / `WorkspaceActionIds`) and service control.
  It has no Avalonia references, so the same layer can be reused by other shells
  (for example an Android client).
- `NyaImageTool.Gui` — thin Avalonia desktop shell (Windows/Linux/macOS).

Features:

- open an image by dropping a file into the window, `File → Open` (`Ctrl+O`),
  a command-line argument or the Explorer context menu; auto-detection or forced
  format (containers, filesystems, kernels, DTB);
- content tree with typed badges (`FS`, `KERNEL`, `DTB`, `BOOT`, `CONT`, `RAW`),
  format/compression/architecture/OS/size/offset/container details, dirty markers;
- node actions: export raw blob (`Ctrl+E`; root rebuilds a dirty image), replace a
  leaf node with a blob from a file (`Ctrl+R`, preserving target arch/os metadata when
  the source has none), drop a child from rebuildable containers (`Delete`, FIT,
  legacy multi, BMU merge, ...);
- stale raw-export warning: when a DTB/FS/container has unsaved in-memory edits, the
  overview shows an amber notice, the toolbar button becomes `Export (raw)*` with an
  amber border and tooltip, and export asks for confirmation until the image is saved;
- kernel inspector: version/banner/build, vermagic, cmdline, architecture/OS/type,
  load/entry, notable features, embedded `.config` with line filter, export of
  `.config` and initramfs;
- Device Tree editor: node/property tree, add/set/delete properties and nodes,
  overlay `.dtbo` apply; dtc-style values (`"text"`, `"a", "b"`, `<0x1 0x2>`,
  `[00 ff]`, empty);
- two-panel filesystem editor (Total Commander / FAR style): local files on the left,
  image filesystem on the right; `F5` copy to the other panel, `F7` mkdir, `F2` rename,
  `F8` delete, `Backspace` up, `Tab` switch panel, `Enter` enter directory; context
  menu, keyboard shortcuts, drag-and-drop between panels (including dropping onto
  populated rows) and import from Explorer; symlink/directory tree export;
- file properties dialog (`Alt+Enter`, toolbar button or image-panel context menu):
  - POSIX permissions as a 12-bit mode with `r/w/x` checkboxes for owner/group/others
    plus `SUID`/`SGID`/`Sticky` and an octal display (`0644`, `04755`);
  - UID/GID with name hints from the image's `/etc/passwd` and `/etc/group`;
  - created/modified timestamps in UTC (`yyyy-MM-dd HH:mm:ss`, "Now" button);
  - xattr list and editor (UTF-8 text or `hex:...` for binary values);
  - capabilities follow the active filesystem writer: unsupported fields are disabled
    and explained in an amber "Filesystem limitations" notice, and unsupported values
    are not overwritten on Apply. POSIX mode/owner is disabled for FAT, exFAT,
    ISO9660, HFS classic and NTFS; timestamps/xattrs come from
    `IFilesystemTimeBuilder`/`IXattrBuilder` (or direct writers: XFS/Btrfs xattrs and
    times, NTFS times only);
- services tab using the existing `ServicePlugin` implementations: **SFTP**
  (`NyaFsSftp`, default port 2222), **NFSv3** (`NyaFsNfs`, 2049 / mount 20048 /
  portmap 0 = off) and **TFTP** (`NyaFsTftp`, UDP 69) with directory and registered
  shares (selected image node exported to a temp file, local file, or `loaded:fs` /
  `loaded:kernel` / `loaded:dtb`); ports are checked before start;
- save (`Ctrl+S`) rebuilds through a temporary file and replaces the target only on
  success; "Save As" (`Ctrl+Shift+S`); open FS/DTB/kernel tabs are restored after
  save when their nodes still exist;
- publish/install helpers: `tools/publish-gui.ps1` and
  `tools/install-gui-context.ps1` (per-user Explorer context menu).

See [gui.md](gui.md) for the full feature list, shortcuts, architecture and limits.

### File properties in the universal model

- `ImageWorkspace.GetFsItemProperties` / `SetFsItemProperties` expose 12-bit mode
  (`0xFFF`, including `SUID 0x800`, `SGID 0x400`, `Sticky 0x200`), uid/gid,
  created/modified UTC timestamps and xattrs for one filesystem item.
- `FsPropertyCapabilities` reports which fields the active writer preserves; direct
  writers are mapped explicitly and `BaseFsWriter` builders are inspected via
  `IXattrBuilder` / `IFilesystemTimeBuilder`.
- CPIO round-trips mode `0644 → 07755` plus uid/gid; ext4 round-trips suid, uid/gid,
  modified/created times and xattrs through a full rebuild.

### Disk layouts and virtual disks (NyaFs 1.28–1.34)

- partition tables: APM, BSD, Sun, SGI, Amiga, Atari, PC-98 and AIX; MBR/GPT
  metadata, 4Kn sector sizes, disk layout validation and raw export, templates
  (move/resize/add/remove), direct disk add/remove/resize/move commands;
- QCOW2 writer and virtual-disk export; QCOW2 v2/v3 backing chains, extended L2,
  compressed/zero clusters; VHD/VDI/VMDK/VHDX fixed/dynamic/sparse images;
- Atari XGM writer, Sun geometry, APM status/free names and Atari BSL preservation.

### More plugins and formats

- bootloaders/containers: UEFI capsules and FV/FFS, Android block OTA data and OTA
  ZIP archives, STM32 images, i.MX/i.MX8 HAB, KWB, SoCFPGA, OMAP and Keystone GP
  images, i.MX8M IVT V3;
- router firmware: Netgear/CHK, Broadcom TRX, D-Link legacy wrappers, encrypted DLK
  variants and camera crypto containers, Tenda/Totolink/AVM uimg, DD-WRT dual-header
  TP-Link, TP-Link safeloader, Buffalo, DrayTek DrayBoot, Sercomm ZIP, D-Link
  HONEYBEE;
- cameras/dashcams: Hikvision, Dahua, HiSilicon HDVS, Tenvis PK2/Smtsec FLS,
  D-Link/Trendnet camera wrappers and DCS-93x flash, Novatek NVTPACK and MStar
  PackTime dashcam containers;
- e-readers: Kindle, Kobo/Tolino and Onyx Boox `update.upx`;
- wearables and MCU: Garmin GCD/RGN, ESP32 calendar/IoT images, NyaMcuFs reader and
  fresh-image writer, MiniFS v2 `lzma_2014` compatibility, raw CPU firmware
  detection, DFU (HackRF/Airspy/PlutoSDR), Goldshell CPB/IUS, Micca Actions
  EZTool/LFI/FWU, Ambarella FwMod/AmbaSysFW and H22 ROMFS, SJCAM SJ10 ROMFS layout.

Format details and samples are in the per-format pages under [`docs/`](README.md).

## Compatibility

- `NyaImageTool` and all public plugins: **1.5.0**, `net10.0`.
- Bundled packages: `NyaFs` **1.34.0**, `NyaLZO` 1.0.4, `NyaXZ` 1.0.4.
- Release package: framework-dependent `win-x64` build (requires the .NET 10
  runtime) with **both** executables: `NyaImageTool.exe` (CLI) and
  `NyaImageTool.Gui.exe` (Avalonia GUI), plugins, docs and local NuGet packages.
- NuGet consumers: `NyaFs` stays at 1.34.0; the GUI adds no new core dependencies.
  `NyaImageTool.Ui.Core` and `NyaImageTool.Gui` are application projects in this
  repository and are not published as NuGet packages.

## Verification

- Public solution builds in Release; the GUI core tests (`UiWorkspaceTests`, 14)
  cover FIT round-trips for FS/DTB/kernel, export/replace/drop, save/save-as,
  action availability, CPIO mode/owner changes, ext4 mode/suid/owner/timestamps/xattr
  persistence and validation.
- GUI manually verified: opening FIT/UBI/ext4 images, kernel/DTB/FS/services tabs,
  DTB property edit and save, SFTP start/stop, file properties for CPIO (limitations
  notice, disabled fields) and ext4 (enabled times/xattrs, apply closes dialog),
  two-panel drag-and-drop in both directions.
- Public `UiWorkspaceTests` 14/14 pass in Release on Windows with .NET 10.
  The full public suite and the heavy corpus suite remain as documented in the CI
  workflow and `docs/testing.md`.

## Upgrade notes

- Start the GUI with `NyaImageTool.Gui.exe` (or `dotnet NyaImageTool.Gui.dll`);
  CLI usage is unchanged.
- Existing plugin projects are bumped to 1.5.0; `NyaFs` package references remain
  1.34.0.
- The GUI loads plugins from `NYAIMAGETOOL_PLUGINS`, `<app>/plugins`, the
  development `NyaImageTool/bin/<config>/net10.0/plugins` folder, or `./plugins`.
  Service plugins (`NyaFsSftp`, `NyaFsNfs`, `NyaFsTftp`) must be present for the
  services tab.
- `tools/install-gui-context.ps1` registers a per-user Explorer context-menu entry
  (`HKCU\Software\Classes\*\shell\NyaImageToolGui`); use `-Uninstall` to remove it.
- File properties are applied to the in-memory image and persisted on `Ctrl+S`;
  fields unsupported by the active filesystem are disabled and preserved as-is.
