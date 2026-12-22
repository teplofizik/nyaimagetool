using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System.Collections.Generic;

namespace NyaFsMcuImage
{
    /// <summary>Intel HEX (IHEX) firmware image. Read-only.</summary>
    public class NyaFsIhexPlugin : CompositeImagePlugin
    {
        public override string Description => "Intel HEX (IHEX) firmware image. Read-only.";

        public NyaFsIhexPlugin() : base("image.ihex", "ihex")
        {
        }

        public override string DisplayName => "Intel HEX firmware image";
        public override string[] Aliases => new[] { "intel-hex", "ihx", "hex-image" };
        public override string[] Extensions => new[] { ".hex", ".ihex", ".ihx" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        public override bool DetectImage(ImageData Image) => IhexImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = IhexImage.TryParse(Image);
            if (Firmware == null)
                return System.Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("firmware.bin", ImageKind.Unknown, null, -1,
                    Firmware.Data.Length, Firmware.Data, CompressionType.IH_COMP_NONE, null,
                    "Intel HEX payload assembled at 0x" + Firmware.Base.ToString("x8"), null, false, false)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = IhexImage.TryParse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("records", Firmware.Records.ToString());
            yield return new KeyValuePair<string, string>("base", "0x" + Firmware.Base.ToString("x8"));
            yield return new KeyValuePair<string, string>("size", Firmware.Size.ToString());

            if (Firmware.Entry.HasValue)
                yield return new KeyValuePair<string, string>("entry", "0x" + Firmware.Entry.Value.ToString("x8"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = IhexImage.TryParse(Image);
            if (Firmware == null)
                return null;

            return "Intel HEX (" + Firmware.Records + " records, 0x" + Firmware.Size.ToString("x") +
                " bytes @0x" + Firmware.Base.ToString("x8") + ")";
        }
    }
}
