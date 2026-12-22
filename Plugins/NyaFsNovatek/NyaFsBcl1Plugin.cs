using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsNovatek
{
    /// <summary>
    /// Novatek BCL1 camera firmware. Decompresses the Mona LZ payload and exposes
    /// it as `firmware.bin`. Read-only.
    /// </summary>
    public class NyaFsBcl1Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "Novatek BCL1 camera firmware. Decompresses the Mona LZ payload and exposes it as `firmware.bin`. " +
            "Read-only.";

        public NyaFsBcl1Plugin() : base("image.bcl1", "bcl1")
        {
        }

        public override string DisplayName => "Novatek BCL1 camera firmware";
        public override string[] Aliases => new[] { "novatek", "novatek-bcl1" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private Bcl1Image CacheImage;

        private Bcl1Image Parse(ImageData Image)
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

                var Parsed = Bcl1Image.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => Bcl1Image.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            byte[] Content = null;
            try
            {
                Content = Firmware.Decompress();
            }
            catch
            {
                Content = null;
            }
            if (Content == null)
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("firmware.bin", ImageKind.Unknown, null,
                    -1, Content.Length, Content,
                    CompressionType.IH_COMP_NONE, null,
                    "Mona LZ -> " + Content.Length + " bytes", null, false, true)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("checksum", "0x" + Firmware.Checksum.ToString("x4"));
            yield return new KeyValuePair<string, string>("algorithm", Firmware.Algorithm.ToString());
            yield return new KeyValuePair<string, string>("uncompressed-size", Firmware.UncompressedSize.ToString());
            yield return new KeyValuePair<string, string>("compressed-size", Firmware.CompressedSize.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "Novatek BCL1 firmware (" + Firmware.UncompressedSize + " bytes uncompressed)";
        }
    }
}
