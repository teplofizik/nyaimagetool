using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link "encimg" firmware (DIR-822, DIR-842, DIR-850L A1/B1, DAP-1665,
    /// DAP-2610, DIR-2610): AES-256-CBC with a key derived from the image
    /// signature and a vendor seed. Read-only.
    /// </summary>
    public sealed class NyaFsEncImgPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link \"encimg\" firmware (DIR-822, DIR-842, DIR-850L A1/B1, DAP-1665, DAP-2610, DIR-2610): AES-256-CBC" +
            "with a key derived from the image signature and a vendor seed. Read-only.";

        public NyaFsEncImgPlugin() : base("image.dlink-encimg", "dlink-encimg")
        {
        }

        public override string DisplayName => "D-Link encimg firmware";
        public override string[] Aliases => new[] { "dlink-encimg", "encimg" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkEncImg CacheImage;

        private DLinkEncImg Parse(ImageData Image, bool Decrypt)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same && ((CacheImage == null) || !Decrypt || (CacheImage.Decrypted != null)))
                    return CacheImage;

                DLinkEncImg Parsed;
                try
                {
                    Parsed = DLinkEncImg.TryParse(Image.ReadArray(0, Image.Length), Decrypt);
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

        public override bool DetectImage(ImageData Image) => Parse(Image, false) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image, true);
            if ((Firmware == null) || (Firmware.Decrypted == null))
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("firmware", ImageKind.Unknown, null, 0,
                    Firmware.Decrypted.Length, Firmware.Decrypted,
                    CompressionType.IH_COMP_NONE, null,
                    "D-Link encimg decrypted payload")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("image-sign", Firmware.Sign);
            yield return new KeyValuePair<string, string>("cipher-offset", $"0x{Firmware.CipherOffset:x}");
            yield return new KeyValuePair<string, string>("cipher-alg", "AES-256-CBC");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                return null;

            return $"D-Link encimg {Firmware.Model} (sign {Firmware.Sign}, AES-256-CBC)";
        }
    }
}
