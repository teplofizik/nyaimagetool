using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>
    /// Samsung DHTB boot image (SM-T280 and similar). The `ANDROID!` payload is
    /// exposed as `boot` for the regular Android boot reader. Read-only.
    /// </summary>
    public sealed class NyaFsDhtbPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Samsung DHTB boot image (SM-T280 and similar). The `ANDROID!` payload is exposed as `boot` for the " +
            "regular Android boot reader. Read-only.";

        public NyaFsDhtbPlugin() : base("image.dhtb", "dhtb")
        {
        }

        public override string DisplayName => "Samsung DHTB boot image";
        public override string[] Aliases => new[] { "dhtb", "samsung-dhtb", "samsung-boot" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DhtbImage CacheImage;

        private DhtbImage Parse(ImageData Image)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same && (CacheImage != null) && (CacheImage.ShaValid || (CacheImage.PayloadSize <= 0)))
                    return CacheImage;

                DhtbImage Parsed = null;
                try
                {
                    if (Image.Length >= DhtbImage.HeaderSize)
                    {
                        var Head = Image.ReadArray(0, DhtbImage.HeaderSize);
                        if (DhtbImage.HasSignature(Head))
                        {
                            // Verify the digest only when the payload is a manageable
                            // prefix; otherwise parse the header alone.
                            var PayloadSize = DhtbImage.ReadPayloadSize(Head);
                            var Verify = (PayloadSize > 0) && (PayloadSize <= 64 * 1024 * 1024) &&
                                ((long)DhtbImage.HeaderSize + PayloadSize <= Image.Length);

                            var Data = Verify
                                ? Image.ReadArray(0, DhtbImage.HeaderSize + PayloadSize)
                                : Head;

                            Parsed = DhtbImage.TryParse(Data, Image.Length, Verify);
                        }
                    }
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

            var Description = Firmware.AndroidPayload
                ? "DHTB payload (ANDROID! boot image)"
                : "DHTB payload";

            return new[]
            {
                new ContainedImage("boot", ImageKind.Unknown, null,
                    Firmware.PayloadOffset, Firmware.PayloadSize, null,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false, Image.Window(Firmware.PayloadOffset, Firmware.PayloadSize))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("payload", $"0x{Firmware.PayloadOffset:x}+0x{Firmware.PayloadSize:x}");
            yield return new KeyValuePair<string, string>("android", Firmware.AndroidPayload ? "yes" : "no");
            yield return new KeyValuePair<string, string>("sha256", Firmware.Sha256);
            yield return new KeyValuePair<string, string>("sha-valid", Firmware.ShaValid ? "ok" : "unchecked");
            if (Firmware.TrailerSize > 0)
                yield return new KeyValuePair<string, string>("trailer", Firmware.TrailerSize.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Sha = Firmware.ShaValid ? ", sha256 ok" : "";
            var Trailer = (Firmware.TrailerSize > 0) ? $", trailer {Firmware.TrailerSize}" : "";
            return $"Samsung DHTB v{Firmware.Version} (payload {Firmware.PayloadSize} bytes{Sha}{Trailer})";
        }
    }
}
