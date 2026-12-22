using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link MH01 camera firmware (E15/E30/R12/R15/R18/M18/M30/M32/M60):
    /// AES-128-CBC OpenSSL container with one of 16 public delink passwords.
    /// Read-only.
    /// </summary>
    public sealed class NyaFsMh01Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link MH01 camera firmware (E15/E30/R12/R15/R18/M18/M30/M32/M60): AES-128-CBC OpenSSL container with one " +
            "of 16 public delink passwords. Read-only.";

        public NyaFsMh01Plugin() : base("image.dlink-mh01", "dlink-mh01")
        {
        }

        public override string DisplayName => "D-Link MH01 camera firmware";
        public override string[] Aliases => new[] { "dlink-mh01", "mh01" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkMh01Image CacheImage;

        private DLinkMh01Image Parse(ImageData Image)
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

                DLinkMh01Image Parsed = null;
                try
                {
                    Parsed = DLinkMh01Image.TryParse(Image.ReadArray(0, Image.Length));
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
                    "D-Link MH01 decrypted payload")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("cipher-offset", $"0x{DLinkMh01Image.CipherOffset:x}");
            yield return new KeyValuePair<string, string>("cipher-length", Firmware.CipherLength.ToString());
            yield return new KeyValuePair<string, string>("iv", Convert.ToHexString(Firmware.Iv).ToLowerInvariant());
            yield return new KeyValuePair<string, string>("cipher-alg", "AES-128-CBC");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"D-Link MH01 camera firmware ({Firmware.Model}, AES-128-CBC)";
        }
    }
}
