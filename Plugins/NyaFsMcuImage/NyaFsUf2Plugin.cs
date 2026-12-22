using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System.Collections.Generic;

namespace NyaFsMcuImage
{
    /// <summary>UF2 (USB Flashing Format) container. Read-only.</summary>
    public class NyaFsUf2Plugin : CompositeImagePlugin
    {
        public override string Description => "UF2 (USB Flashing Format) container. Read-only.";

        public NyaFsUf2Plugin() : base("image.uf2", "uf2")
        {
        }

        public override string DisplayName => "UF2 (USB Flashing Format) image";
        public override string[] Aliases => new[] { "uf2-format", "rp2040-uf2" };
        public override string[] Extensions => new[] { ".uf2" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        public override bool DetectImage(ImageData Image) => Uf2Image.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Uf2Image.TryParse(Image);
            if (Firmware == null)
                return System.Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("firmware.bin", ImageKind.Unknown, null, -1,
                    Firmware.Data.Length, Firmware.Data, CompressionType.IH_COMP_NONE, null,
                    "UF2 payload assembled at 0x" + Firmware.Base.ToString("x8"), null, false, false)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Uf2Image.TryParse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("blocks", Firmware.Blocks.ToString());
            yield return new KeyValuePair<string, string>("base", "0x" + Firmware.Base.ToString("x8"));
            yield return new KeyValuePair<string, string>("size", Firmware.Size.ToString());
            yield return new KeyValuePair<string, string>("flags", "0x" + Firmware.Flags.ToString("x8"));

            if (Firmware.HasFamily)
                yield return new KeyValuePair<string, string>("family", "0x" + Firmware.Family.ToString("x8"));

            if (Firmware.Md5 != null)
                yield return new KeyValuePair<string, string>("md5", System.Convert.ToHexString(Firmware.Md5).ToLowerInvariant());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Uf2Image.TryParse(Image);
            if (Firmware == null)
                return null;

            var Family = Firmware.HasFamily ? ", family 0x" + Firmware.Family.ToString("x8") : "";
            return "UF2 (" + Firmware.Blocks + " blocks, 0x" + Firmware.Size.ToString("x") +
                " bytes @0x" + Firmware.Base.ToString("x8") + Family + ")";
        }
    }
}
