using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link/BDCOM BDCO firmware (DI-1750, DI-2630, DI-3660). The header is
    /// parsed, the vendor-compressed payload is exposed verbatim as `payload`
    /// until the codec is reversed. Read-only.
    /// </summary>
    public sealed class NyaFsBdcoPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link/BDCOM BDCO firmware (DI-1750, DI-2630, DI-3660). The header is parsed, the vendor-compressed " +
            "payload is exposed verbatim as `payload` until the codec is reversed. Read-only.";

        public NyaFsBdcoPlugin() : base("image.bdco", "bdco")
        {
        }

        public override string DisplayName => "D-Link BDCOM firmware";
        public override string[] Aliases => new[] { "bdco", "dlink-bdco", "bdcom" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BdcoImage CacheImage;

        private BdcoImage Parse(ImageData Image)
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

                BdcoImage Parsed;
                try
                {
                    Parsed = BdcoImage.TryParse(Image.ReadArray(0, Image.Length));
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

            var Data = new byte[Firmware.PayloadSize];
            Buffer.BlockCopy(Firmware.Raw, Firmware.PayloadOffset, Data, 0, Firmware.PayloadSize);

            return new[]
            {
                new ContainedImage("payload", ImageKind.Unknown, null,
                    Firmware.PayloadOffset, Firmware.PayloadSize, Data,
                    CompressionType.IH_COMP_NONE, null,
                    "BDCO vendor-compressed payload (codec not reversed)")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("header", $"0x{Firmware.HeaderSize:x}");
            yield return new KeyValuePair<string, string>("payload", $"0x{Firmware.PayloadOffset:x}+0x{Firmware.PayloadSize:x}");
            yield return new KeyValuePair<string, string>("block", $"0x{Firmware.BlockSize:x}/0x{Firmware.BlockSizeWithHeader:x}");
            if (!String.IsNullOrEmpty(Firmware.Firmware))
                yield return new KeyValuePair<string, string>("firmware", Firmware.Firmware);
            yield return new KeyValuePair<string, string>("version-tag", Firmware.VersionTag);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Name = String.IsNullOrEmpty(Firmware.Firmware) ? "" : " " + Firmware.Firmware;
            return $"D-Link BDCOM BDCO v{Firmware.Version}{Name} (payload {Firmware.PayloadSize} bytes, " +
                $"vendor codec, tag {Firmware.VersionTag})";
        }
    }
}
