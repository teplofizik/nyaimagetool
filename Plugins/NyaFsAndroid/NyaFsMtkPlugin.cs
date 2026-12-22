using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>MediaTek LK partition image. Read-only.</summary>
    public sealed class NyaFsMtkPlugin : CompositeImagePlugin
    {
        public override string Description => "MediaTek LK partition image. Read-only.";

        public NyaFsMtkPlugin() : base("image.mtk", "mtk")
        {
        }

        public override string DisplayName => "MediaTek LK image";
        public override string[] Aliases => new[] { "mtk", "mediatek", "lk-image", "mtk-lk" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private MtkLkImage CacheImage;

        private MtkLkImage Parse(ImageData Image)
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

                MtkLkImage Parsed = null;
                try
                {
                    Parsed = MtkLkImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Mtk = Parse(Image);
            if (Mtk == null)
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("lk.bin", ImageKind.Unknown, null,
                    -1, Mtk.Payload.Length, Mtk.Payload, CompressionType.IH_COMP_NONE, null,
                    "MediaTek LK payload " + Mtk.Name)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Mtk = Parse(Image);
            if (Mtk == null)
                yield break;

            yield return new KeyValuePair<string, string>("name", Mtk.Name);
            yield return new KeyValuePair<string, string>("payload-size", Mtk.PayloadSize.ToString());
            yield return new KeyValuePair<string, string>("load-address", "0x" + Mtk.LoadAddress.ToString("x8"));
            yield return new KeyValuePair<string, string>("mode", "0x" + Mtk.Mode.ToString("x8"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Mtk = Parse(Image);
            if (Mtk == null)
                return null;

            return "MediaTek LK (" + Mtk.Name + ", " + Mtk.PayloadSize + " bytes)";
        }
    }
}
