# NyaFsImageInfo

Header-only image metadata reader (`image.image-info`, aliases `imageinfo`,
`img-info`, `photo`, `exif`).

It does not decode pixels, render thumbnails or convert formats. `inspect`
reports the container type and metadata from headers:

| Format | Reported fields |
|---|---|
| JPEG | dimensions, precision, components/color, baseline/progressive, EXIF, XMP, ICC, comment |
| PNG | dimensions, bit depth/color type, interlace, frames (`acTL`), text chunks, `eXIf`, ICC |
| GIF | screen size, palette depth, frame count, transparency |
| BMP | dimensions, bit depth, compression |
| TIFF | dimensions, bits, compression, photometric, EXIF IFD |
| WebP | VP8/VP8L/VP8X dimensions, alpha, animation frames, EXIF/XMP/ICC |
| HEIF/AVIF | brand, `ispe` dimensions, bit depth, Exif/mime item presence |

EXIF fields include orientation, camera make/model, lens, software, original
timestamp, exposure, f-number, ISO, focal length and GPS coordinates. All values
are exposed through `ReadOptions` (`width`, `height`, `format`, `compression`,
`camera-model`, `gps`, `text/<key>`, ...); the plugin has no child images.

Read-only. Corrupt/truncated headers are rejected; a valid container with a
non-fatal EXIF problem still reports the image metadata.

Validated with small JPEG/GIF/PNG/BMP/TIFF/WebP/AVIF fixtures and synthetic
truncated inputs.

## Samples

- No vendor samples needed: fixtures are generated in `NyaFsTests/Fixtures/images/*` (JPEG/PNG/GIF/BMP/TIFF/WebP/AVIF). Tests: `ImageInfoTests`.
