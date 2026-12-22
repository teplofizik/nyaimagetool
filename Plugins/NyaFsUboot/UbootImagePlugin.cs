using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;

namespace NyaFsUboot
{
    /// <summary>
    /// Read-only detection of a raw U-Boot bootloader binary (u-boot.bin / u-boot-spl.bin).
    /// Uses the compiler banner because the raw format has no magic; the plugin has a low
    /// priority so regular containers, kernels and filesystems are detected first.
    /// </summary>
    public class UbootImagePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Read-only detection of a raw U-Boot bootloader binary (u-boot.bin / u-boot-spl.bin). Uses the compiler " +
            "banner because the raw format has no magic; the plugin has a low priority so regular containers, kernels " +
            "and filesystems are detected first.";

        public UbootImagePlugin() : base("image.uboot", "uboot") { }

        public override string DisplayName => "U-Boot bootloader";

        public override string[] Aliases => new[] { "u-boot", "uboot.bin", "u-boot.bin", "spl" };

        public override int Priority => -100;

        public override bool SupportWrite => false;

        public override bool PreserveUnknownChildren => true;

        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;

        public override bool DetectImage(ImageData Image) => UbootBinary.TryParse(Image, out _);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            if (!UbootBinary.TryParse(Image, out _))
                return new ContainedImage[0];

            return new ContainedImage[]
            {
                new ContainedImage("payload", ImageKind.Unknown, "raw", 0, Image.Length, null)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            if (!UbootBinary.TryParse(Image, out var Info))
                yield break;

            yield return new KeyValuePair<string, string>("kind", Info.Kind);
            yield return new KeyValuePair<string, string>("version", Info.Version);
            if (!String.IsNullOrEmpty(Info.Build))
                yield return new KeyValuePair<string, string>("build", Info.Build);
            if (!String.IsNullOrEmpty(Info.Extra))
                yield return new KeyValuePair<string, string>("extra", Info.Extra);
            yield return new KeyValuePair<string, string>("banner-offset", $"0x{Info.Offset:x}");
        }

        public override string ReadDescription(ImageData Image) =>
            UbootBinary.TryParse(Image, out var Info) ? Info.Banner : null;
    }
}
