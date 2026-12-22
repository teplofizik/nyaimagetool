using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// Alpha Networks / D-Link / Trendnet camera firmware wrapper with the
    /// "=== Firmware Boundary ===" script preamble; supports byteswap32
    /// (TV-IP572PI, DCS-942L/5211L/5222L A) and inverted CramFS images
    /// (DCS-5605/5635/3411/3430). Read-only.
    /// </summary>
    public sealed class NyaFsAlphaFirmwarePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Alpha Networks / D-Link / Trendnet camera firmware wrapper with the \"=== Firmware Boundary ===\" script" +
            "preamble; supports byteswap32 (TV-IP572PI, DCS-942L/5211L/5222L A) and inverted CramFS images" +
            "(DCS-5605/5635/3411/3430). Read-only.";

        public NyaFsAlphaFirmwarePlugin() : base("image.alpha-fwscript", "alpha-fwscript")
        {
        }

        public override string DisplayName => "Alpha Networks camera firmware wrapper";
        public override string[] Aliases => new[]
        {
            "alpha-fwscript", "alphanetworks", "dlink-camera-script", "trendnet-camera-script"
        };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 119;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AlphaFirmwareImage CacheImage;

        private AlphaFirmwareImage Parse(ImageData Image)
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

                AlphaFirmwareImage Parsed = null;
                try
                {
                    Parsed = AlphaFirmwareImage.TryParse(Image.ReadArray(0, Image.Length));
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
                new ContainedImage("firmware", ImageKind.Unknown, null, 0,
                    Firmware.Decoded.Length, Firmware.Decoded, CompressionType.IH_COMP_NONE, null,
                    "Alpha Networks camera firmware (" + Firmware.Transform + " payload)")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            if (!String.IsNullOrEmpty(Firmware.Vendor))
                yield return new KeyValuePair<string, string>("vendor", Firmware.Vendor);
            if (!String.IsNullOrEmpty(Firmware.HwBoard))
                yield return new KeyValuePair<string, string>("hwboard", Firmware.HwBoard);
            if (!String.IsNullOrEmpty(Firmware.HwVersion))
                yield return new KeyValuePair<string, string>("hwversion", Firmware.HwVersion);
            yield return new KeyValuePair<string, string>("transform", Firmware.Transform);
            yield return new KeyValuePair<string, string>("payload-offset", $"0x{Firmware.PayloadOffset:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "Alpha Networks camera firmware (" + Firmware.Transform +
                (String.IsNullOrEmpty(Firmware.HwBoard) ? "" : ", " + Firmware.HwBoard) + ")";
        }
    }
}
