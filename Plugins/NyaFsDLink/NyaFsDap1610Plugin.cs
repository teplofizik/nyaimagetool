using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link DAP-1610 B1 firmware: OpenSSL AES-256-CBC container with the
    /// public delink password; decrypted payload is a TAR archive. Read-only.
    /// </summary>
    public sealed class NyaFsDap1610Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link DAP-1610 B1 firmware: OpenSSL AES-256-CBC container with the public delink password; decrypted " +
            "payload is a TAR archive. Read-only.";

        public NyaFsDap1610Plugin() : base("image.dlink-dap1610", "dlink-dap1610")
        {
        }

        public override string DisplayName => "D-Link DAP-1610 B1 firmware";
        public override string[] Aliases => new[] { "dlink-dap1610", "dap-1610", "dap1610" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 118;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkDap1610Image CacheImage;

        private DLinkDap1610Image Parse(ImageData Image)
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

                DLinkDap1610Image Parsed = null;
                try
                {
                    Parsed = DLinkDap1610Image.TryParse(Image.ReadArray(0, Image.Length));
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
                    Firmware.Decrypted.Length, Firmware.Decrypted,
                    CompressionType.IH_COMP_NONE, null,
                    "D-Link DAP-1610 decrypted TAR payload")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("cipher-offset", "0x0");
            yield return new KeyValuePair<string, string>("cipher-alg", "AES-256-CBC");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "D-Link DAP-1610 B1 firmware (AES-256-CBC, TAR payload)";
        }
    }
}
