using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link legacy opaque firmware: Ubicom `fa32 0080` (DGL-4100/4300,
    /// DIR-628/635/855), `D-Link_W/D/T` raw code and old legacy signatures.
    /// The payload is exposed verbatim. Read-only.
    /// </summary>
    public sealed class NyaFsDLinkLegacyPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link legacy opaque firmware: Ubicom `fa32 0080` (DGL-4100/4300, DIR-628/635/855), `D-Link_W/D/T` raw " +
            "code and old legacy signatures. The payload is exposed verbatim. Read-only.";

        public NyaFsDLinkLegacyPlugin() : base("image.dlink-legacy", "dlink-legacy")
        {
        }

        public override string DisplayName => "D-Link legacy firmware";
        public override string[] Aliases => new[] { "dlink-legacy", "dlink-fa32", "fa32", "ubicom", "d-link-legacy" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 101;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkLegacyImage CacheImage;

        private DLinkLegacyImage Parse(ImageData Image)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same)
                    return CacheImage;

                DLinkLegacyImage Parsed = null;
                try
                {
                    if ((Image.Length >= 16) && (Image.Length <= DLinkLegacyImage.MaxImageSize))
                        Parsed = DLinkLegacyImage.TryParse(Image);
                }
                catch
                {
                    Parsed = null;
                }

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => Parse(Image) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("payload", ImageKind.Unknown, null,
                    Firmware.PayloadOffset, Firmware.PayloadSize, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"D-Link legacy {Firmware.Variant} payload", null,
                    false, false, Image.Window(Firmware.PayloadOffset, Firmware.PayloadSize))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("variant", Firmware.Variant);
            yield return new KeyValuePair<string, string>("signature", Firmware.Signature);
            if (Firmware.ImageSize != 0)
                yield return new KeyValuePair<string, string>("image-size", Firmware.ImageSize.ToString());
            if (Firmware.Checksum != 0)
                yield return new KeyValuePair<string, string>("checksum", $"0x{Firmware.Checksum:x8}");
            yield return new KeyValuePair<string, string>("payload",
                $"0x{Firmware.PayloadOffset:x}+0x{Firmware.PayloadSize:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"D-Link legacy {Firmware.Variant} firmware (payload {Firmware.PayloadSize} bytes)";
        }
    }
}
