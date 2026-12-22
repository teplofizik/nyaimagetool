using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsUboot
{
    /// <summary>Freescale/NXP i.MX boot image (image.imx, read-only).</summary>
    public sealed class NyaFsImxImagePlugin : CompositeImagePlugin
    {
        public override string Description => "Freescale/NXP i.MX boot image (image.imx, read-only).";

        public NyaFsImxImagePlugin() : base("image.imx", "imx")
        {
        }

        public override string DisplayName => "Freescale/NXP i.MX boot image";
        public override string[] Aliases => new[] { "imx", "imximage", "imx-image", "imx-boot", "imx8mimage", "imx8m", "imx8m-boot" };
        public override string[] Extensions => new[] { ".imx" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static ImxImage Parse(ImageData Image)
        {
            if ((Image == null) || !Image.CanMaterialize || (Image.Length > ImxImage.MaxParseSize))
                return null;
            try
            {
                return ImxImage.TryParse(Image.Materialize());
            }
            catch
            {
                return null;
            }
        }

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 0x30) || (Image.Length > ImxImage.MaxParseSize))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, 0x100));
                return ImxImage.LooksLike(Prefix, Image.Length);
            }
            catch
            {
                return false;
            }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return Array.Empty<ContainedImage>();
            long PayloadLength = Image.Length - Img.PayloadOffset;
            return new[]
            {
                new ContainedImage("payload", ImageKind.Unknown, null, Img.PayloadOffset, PayloadLength,
                    null, CompressionType.IH_COMP_NONE, null,
                    $"i.MX V{Img.Version} payload (trailing 4K padding included)", null,
                    false, true, Image.Window(Img.PayloadOffset, PayloadLength, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                yield break;
            yield return new KeyValuePair<string, string>("version", Img.Version.ToString());
            yield return new KeyValuePair<string, string>("entry-point", $"0x{Img.EntryPoint:x8}");
            yield return new KeyValuePair<string, string>("load-address", $"0x{Img.LoadAddress:x8}");
            yield return new KeyValuePair<string, string>("payload-offset", Img.PayloadOffset.ToString());
            yield return new KeyValuePair<string, string>("payload-size", (Image.Length - Img.PayloadOffset).ToString());
            yield return new KeyValuePair<string, string>("dcd-pointer", $"0x{Img.DcdPtr:x8}");
            if (Img.Version == 1)
            {
                yield return new KeyValuePair<string, string>("dcd-pointer-pointer", $"0x{Img.DcdPtrPtr:x8}");
                yield return new KeyValuePair<string, string>("barker", $"0x{Img.Barker:x}");
            }
            else
            {
                yield return new KeyValuePair<string, string>("ivt-self", $"0x{Img.Self:x8}");
                yield return new KeyValuePair<string, string>("boot-data-pointer", $"0x{Img.BootDataPtr:x8}");
                yield return new KeyValuePair<string, string>("boot-data-size", Img.BootDataSize.ToString());
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return null;
            return $"Freescale i.MX image V{Img.Version} (entry 0x{Img.EntryPoint:x8}, " +
                $"load 0x{Img.LoadAddress:x8}, payload @0x{Img.PayloadOffset:x})";
        }
    }
}
