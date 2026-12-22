using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFsFlashLayout.Types;
using System;
using System.Collections.Generic;

namespace NyaFsFlashLayout
{
    /// <summary>
    /// Raw SPI-NOR flash dump found on IP cameras (Ingenic T-series, Anyka, Goke,
    /// Rockchip RV1103, Allwinner V837S, ...). Partitions are exposed as Unknown
    /// elements so the regular pipeline detects the kernel / SquashFS / JFFS /
    /// JFFS2 / ROMFS inside each one.
    /// </summary>
    public class NyaFsFlashLayoutPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Raw SPI-NOR flash dump found on IP cameras (Ingenic T-series, Anyka, Goke, Rockchip RV1103, Allwinner " +
            "V837S, ...). Partitions are exposed as Unknown elements so the regular pipeline detects the kernel / " +
            "SquashFS / JFFS / JFFS2 / ROMFS inside each one.";

        public NyaFsFlashLayoutPlugin() : base("image.flash", "flash")
        {
        }

        public override string DisplayName => "SPI flash layout";
        public override string[] Aliases => new[] { "spiflash", "spi-nor", "nor" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;

        public override bool SupportWrite => true;
        public override bool PreserveUnknownChildren => true;

        // A dropped region is erased (0xFF); the slot itself is kept.
        public override bool SupportChildDrop => true;

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < FlashLayout.MinSize))
                return false;

            return FlashLayout.TryParse(Image.Raw, (int)Image.Offset, (int)Image.Length, out _);
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            if ((Image == null) || (Image.Length < FlashLayout.MinSize))
                return Array.Empty<ContainedImage>();

            if (!FlashLayout.TryParse(Image.Raw, (int)Image.Offset, (int)Image.Length, out var Layout))
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>(Layout.Regions.Length);
            foreach (var Region in Layout.Regions)
            {
                // Never expose a region that is exactly this image again.
                if ((Region.Offset == 0) && (Region.Size == Image.Length))
                    continue;

                var Position = (int)(Image.Offset + Region.Offset);
                var Length = (int)Region.Size;
                var Content = new byte[Length];
                Buffer.BlockCopy(Image.Raw, Position, Content, 0, Length);

                Result.Add(new ContainedImage(Region.Name, ImageKind.Unknown, null,
                    Region.Offset, Region.Size, Content));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            if ((Image?.Raw == null) || (Image.Length < FlashLayout.MinSize))
                yield break;

            if (!FlashLayout.TryParse(Image.Raw, (int)Image.Offset, (int)Image.Length, out var Layout))
                yield break;

            yield return new KeyValuePair<string, string>("layout",
                (Layout.Source == FlashLayoutSource.MtdParts) ? "mtdparts" : "heuristic");
            if (!String.IsNullOrEmpty(Layout.Device))
                yield return new KeyValuePair<string, string>("device", Layout.Device);
            yield return new KeyValuePair<string, string>("partitions", Layout.Regions.Length.ToString());

            for (var I = 0; I < Layout.Regions.Length; I++)
            {
                var Region = Layout.Regions[I];
                yield return new KeyValuePair<string, string>($"partition.{I}",
                    $"{Region.Name} @0x{Region.Offset:x}+0x{Region.Size:x}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            if ((Image?.Raw == null) || (Image.Length < FlashLayout.MinSize))
                return null;

            if (!FlashLayout.TryParse(Image.Raw, (int)Image.Offset, (int)Image.Length, out var Layout))
                return null;

            var Kind = (Layout.Source == FlashLayoutSource.MtdParts)
                ? $"mtdparts{(String.IsNullOrEmpty(Layout.Device) ? "" : " " + Layout.Device)}"
                : "heuristic";
            return $"SPI flash layout, {Layout.Regions.Length} partitions ({Kind})";
        }

        public override byte[] Build(BaseImageBlob Blob, out string Error) =>
            FlashLayoutWriter.Build(Blob, out Error);
    }
}
