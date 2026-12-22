using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsSony
{
    /// <summary>
    /// Sony TPZL partition image. Decompresses the LZ77/stored blocks and exposes
    /// the result as `partition.bin` so the normal pipeline can detect cramfs,
    /// SquashFS or a raw payload. Read-only.
    /// </summary>
    public class NyaFsTpzlPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Sony TPZL partition image. Decompresses the LZ77/stored blocks and exposes the result as `partition.bin` " +
            "so the normal pipeline can detect cramfs, SquashFS or a raw payload. Read-only.";

        public NyaFsTpzlPlugin() : base("image.tpzl", "tpzl")
        {
        }

        public override string DisplayName => "Sony TPZL partition";
        public override string[] Aliases => new[] { "lzpt", "sony-tpzl" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SonyTpzlImage CacheImage;

        private SonyTpzlImage Parse(ImageData Image)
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

                var Parsed = SonyTpzlImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => SonyTpzlImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Partition = Parse(Image);
            if (Partition == null)
                return Array.Empty<ContainedImage>();

            var Content = Partition.Decompress();
            if (Content == null)
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("partition.bin", ImageKind.Unknown, null,
                    -1, Content.Length, Content,
                    CompressionType.IH_COMP_NONE, null,
                    "TPZL partition (" + Partition.Entries.Length + " blocks, " +
                    Content.Length + " bytes)", null, false, true)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Partition = Parse(Image);
            if (Partition == null)
                yield break;

            yield return new KeyValuePair<string, string>("block-size", Partition.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("blocks", Partition.Entries.Length.ToString());
            yield return new KeyValuePair<string, string>("uncompressed-size", Partition.DecompressedSize.ToString());
            yield return new KeyValuePair<string, string>("toc-offset", "0x" + Partition.TocOffset.ToString("x"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Partition = Parse(Image);
            if (Partition == null)
                return null;

            return "Sony TPZL partition (" + Partition.Entries.Length + " blocks, " +
                Partition.DecompressedSize + " bytes)";
        }
    }
}
