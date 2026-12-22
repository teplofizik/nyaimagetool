using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>
    /// Android sparse image. Expands the chunks and exposes `disk.img` so the
    /// usual filesystem detection can run. Read-only.
    /// </summary>
    public class NyaFsSparsePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Android sparse image. Expands the chunks and exposes `disk.img` so the usual filesystem detection can " +
            "run. Read-only.";

        public NyaFsSparsePlugin() : base("image.sparse", "sparse")
        {
        }

        public override string DisplayName => "Android sparse image";
        public override string[] Aliases => new[] { "simg", "android-sparse" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AndroidSparseImage CacheImage;

        private AndroidSparseImage Parse(ImageData Image)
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

                var Parsed = AndroidSparseImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => AndroidSparseImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Sparse = Parse(Image);
            if (Sparse == null)
                return Array.Empty<ContainedImage>();

            var Content = Sparse.Expand();
            if (Content == null)
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("disk.img", ImageKind.Unknown, null,
                    -1, Content.Length, Content,
                    CompressionType.IH_COMP_NONE, null,
                    "sparse -> " + Content.Length + " bytes", null, false, true)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Sparse = Parse(Image);
            if (Sparse == null)
                yield break;

            yield return new KeyValuePair<string, string>("block-size", Sparse.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("blocks", Sparse.TotalBlocks.ToString());
            yield return new KeyValuePair<string, string>("chunks", Sparse.TotalChunks.ToString());
            yield return new KeyValuePair<string, string>("expanded-size", Sparse.ExpandedSize.ToString());
            if (Sparse.ImageChecksum != 0)
                yield return new KeyValuePair<string, string>("image-crc", "0x" + Sparse.ImageChecksum.ToString("x8"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Sparse = Parse(Image);
            if (Sparse == null)
                return null;

            return "Android sparse image (" + Sparse.TotalBlocks + " blocks, " +
                Sparse.TotalChunks + " chunks, " + Sparse.ExpandedSize + " bytes)";
        }
    }
}
