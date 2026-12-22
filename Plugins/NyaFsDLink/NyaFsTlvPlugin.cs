using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link TLV (magic 64 80 19 40) encrypted firmware: key is derived from
    /// the model and board id in the header (HMAC-SHA1 + MD5 EVP_BytesToKey).
    /// Read-only.
    /// </summary>
    public sealed class NyaFsTlvPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link TLV (magic 64 80 19 40) encrypted firmware: key is derived from the model and board id in the " +
            "header (HMAC-SHA1 + MD5 EVP_BytesToKey). Read-only.";

        public NyaFsTlvPlugin() : base("image.dlink-tlv", "dlink-tlv")
        {
        }

        public override string DisplayName => "D-Link TLV encrypted firmware";
        public override string[] Aliases => new[] { "dlink-tlv", "tlv-enc", "dlink-tlv-enc" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkTlvImage CacheImage;

        private DLinkTlvImage Parse(ImageData Image)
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

                DLinkTlvImage Parsed = null;
                try
                {
                    Parsed = DLinkTlvImage.TryParse(Image.ReadArray(0, Image.Length));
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
                    "D-Link TLV decrypted payload")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("board-id", Firmware.BoardId);
            yield return new KeyValuePair<string, string>("key", Firmware.Key);
            yield return new KeyValuePair<string, string>("cipher-offset", $"0x{DLinkTlvImage.HeaderSize:x}");
            yield return new KeyValuePair<string, string>("cipher-alg", "AES-256-CBC");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"D-Link TLV firmware ({Firmware.Model}, board {Firmware.BoardId}, AES-256-CBC)";
        }
    }
}
