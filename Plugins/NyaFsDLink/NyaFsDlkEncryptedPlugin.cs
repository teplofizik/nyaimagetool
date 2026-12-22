using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// Older D-Link DLK encrypted firmware (per-block AES-256-CBC with the
    /// public MH01/delink keys). Distinct from the unencrypted DLK6 section
    /// container in image.dlink-dlk; read-only.
    /// </summary>
    public sealed class NyaFsDlkEncryptedPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Older D-Link DLK encrypted firmware (per-block AES-256-CBC with the public MH01/delink keys). Distinct " +
            "from the unencrypted DLK6 section container in image.dlink-dlk; read-only.";

        public NyaFsDlkEncryptedPlugin() : base("image.dlink-dlk-aes", "dlink-dlk-aes")
        {
        }

        public override string DisplayName => "D-Link encrypted DLK firmware";
        public override string[] Aliases => new[] { "dlink-dlk-aes", "dlk-aes", "dlk-enc", "dlink-dlk-old" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkDlkEncryptedImage CacheImage;

        private DLinkDlkEncryptedImage Parse(ImageData Image)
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

                DLinkDlkEncryptedImage Parsed = null;
                try
                {
                    Parsed = DLinkDlkEncryptedImage.TryParse(Image.ReadArray(0, Image.Length));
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
                    "D-Link DLK decrypted payload")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("block-size", Firmware.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("cipher-offset", $"0x{Firmware.CipherOffset:x}");
            yield return new KeyValuePair<string, string>("cipher-length", Firmware.CipherLength.ToString());
            yield return new KeyValuePair<string, string>("cipher-alg", "AES-256-CBC");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"D-Link encrypted DLK firmware ({Firmware.Model}, AES-256-CBC, " +
                $"{Firmware.BlockSize}-byte blocks)";
        }
    }
}
