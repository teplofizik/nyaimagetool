using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link R95/M95/R36/M36 camera firmware: AES-256-CBC OpenSSL container
    /// with four public delink passwords; decrypted payload is a DTB. Read-only.
    /// </summary>
    public sealed class NyaFsR95Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link R95/M95/R36/M36 camera firmware: AES-256-CBC OpenSSL container with four public delink passwords; " +
            "decrypted payload is a DTB. Read-only.";

        public NyaFsR95Plugin() : base("image.dlink-r95", "dlink-r95")
        {
        }

        public override string DisplayName => "D-Link R95/M95/R36/M36 camera firmware";
        public override string[] Aliases => new[] { "dlink-r95", "r95", "m95", "r36", "m36" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkR95Image CacheImage;

        private DLinkR95Image Parse(ImageData Image)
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

                DLinkR95Image Parsed = null;
                try
                {
                    Parsed = DLinkR95Image.TryParse(Image.ReadArray(0, Image.Length));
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
                new ContainedImage("dtb", ImageKind.Devtree, null, 0,
                    Firmware.Decrypted.Length, Firmware.Decrypted,
                    CompressionType.IH_COMP_NONE, null,
                    "D-Link " + Firmware.Model + " decrypted device tree")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("cipher-offset", $"0x{Firmware.CipherOffset:x}");
            yield return new KeyValuePair<string, string>("cipher-alg", "AES-256-CBC");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"D-Link {Firmware.Model} camera firmware (AES-256-CBC, DTB payload)";
        }
    }
}
