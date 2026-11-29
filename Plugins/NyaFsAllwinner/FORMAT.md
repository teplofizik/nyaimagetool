# Allwinner IMAGEWTY format (brief)

Reference: https://github.com/Ithamar/awutils/blob/master/imagewty.h (see also NyaFsAllwinner/Types/WtyImage.cs).

- Magic `"IMAGEWTY"` at 0x00; `header_version` at 0x08: `0x0100` or `0x0300`.
- Main header: `header_size` (0x0C), `ram_base` (0x10), `format_version` (0x14, `0x100234`),
  `image_size` (0x18), `image_header_size` (0x1C).
- Image header at 0x20 (`IMAGEWTY_HEADER`): `pid`(0x00), `vid`(0x04), `hardware_id`(0x08),
  `firmware_id`(0x0C), `num_files`(0x18). For v0x0300 the fields are shifted by +4.
- For each file `i` (0..num_files-1) a 1024-byte `file_header` at `1024 * (1 + i)`:
  `filename_len`(0x00), `total_header_size`(0x04), `maintype`(0x08, 8), `subtype`(0x10, 16),
  then (with a version-dependent +0x100 field offset for 0x0300):
  `stored_length`, `original_length`, `offset`, and `filename` (up to 256).

Data of partition `i` = `[offset, offset + original_length)`.

## Writing

`store <out.img> all wty` rebuilds an `IMAGEWTY` container from the loaded build plan. For a
loaded WTY image it preserves the original file headers, main/sub types and top-level
metadata; partition data is taken from the plan children. It can also create a new
container from the loaded kernel (`kernel`), filesystem (`rootfs`) and DTB (`sunxi.fex`).

The writer uses 256-byte data alignment and 1024-byte total alignment, with the
selected header version (`0x0100` or `0x0300`).

## Allwinner eGON (full_img.fex)

`image.egon` (Priority 110, aliases `sunxi-egon`/`boot0`/`egon-bt0`) parses the
eGON `full_img.fex` boot container. Header at 0x00: ARM branch, `eGON.BT0` at
0x04, checksum at 0x0C, `boot0_length` at 0x10. Partitions are located
heuristically like awutils/sjcam:

- Android `boot` at `0x40000` (fallback `0x20000`, `0x8000`), sized from the
  v0 boot header;
- SquashFS `rootfs` scanned from `0x100000` (4 KiB steps) using `bytes_used`;
- JFFS2 `data` scanned from `0x700000` (64 KiB steps);
- JPEG `splash_N` in the tail (0x780000+, EOF by `FF D9`).

`boot0` itself is the container header and is not exposed as a child (prevents
recursive detection); it is reported as `boot0-size`/checksum in the options.

## Allwinner shuffled SquashFS superblock

Some Tina/CarPlay builds (sun8iw19 T86B1/T86BA, 2024+) store the SquashFS superblock
with `inode_count` at `0x1C` instead of `0x04`, shifting the following fields by -4.
`fs.squashfs-allwinner` (Priority 150, aliases `sunxi-squashfs`/`squashfs-sunxi`)
detects this, rotates the first `0x20` bytes back into the standard order in memory,
and reads the image through the normal SquashFS reader. Standard images are left to
the core `fs.squashfs` plugin. Reference: `unpack_fw.py` (`fix_header`).
