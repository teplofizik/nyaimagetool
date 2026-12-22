using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>Qualcomm/LG bootloader imgdata splash container. Read-only.</summary>
    public sealed class NyaFsImgdataPlugin : CompositeImagePlugin
    {
        public override string Description => "Qualcomm/LG bootloader imgdata splash container. Read-only.";

        public NyaFsImgdataPlugin() : base("image.android-imgdata", "android-imgdata")
        {
        }

        public override string DisplayName => "Android imgdata (LG/Qualcomm splash)";
        public override string[] Aliases => new[] { "android-imgdata", "imgdata", "lg-imgdata", "qualcomm-imgdata" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AndroidImgdataImage CacheImage;

        private AndroidImgdataImage Parse(ImageData Image)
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

                AndroidImgdataImage Parsed = null;
                try
                {
                    Parsed = AndroidImgdataImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Imgdata = Parse(Image);
            if (Imgdata == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Entry in Imgdata.Entries)
            {
                if ((Entry.Width == 0) || (Entry.Height == 0))
                    continue;

                var Png = Imgdata.ToPng(Entry, out var Error);
                if ((Png == null) || (Png.Length == 0))
                    continue;
                Result.Add(new ContainedImage(Entry.Name + ".png", ImageKind.Unknown, null,
                    -1, Png.Length, Png, CompressionType.IH_COMP_NONE, null,
                    "IMGData splash " + Entry.Width + "x" + Entry.Height + " at " + Entry.X + "," + Entry.Y));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Imgdata = Parse(Image);
            if (Imgdata == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Imgdata.Version.ToString());
            yield return new KeyValuePair<string, string>("images", Imgdata.NumFiles.ToString());
            yield return new KeyValuePair<string, string>("padding", Imgdata.PaddingA + "," + Imgdata.PaddingB);

            foreach (var Entry in Imgdata.Entries)
                yield return new KeyValuePair<string, string>("image/" + Entry.Name,
                    Entry.Width + "x" + Entry.Height + " at " + Entry.X + "," + Entry.Y +
                    ", offset 0x" + Entry.Offset.ToString("x") + ", size " + Entry.Size);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Imgdata = Parse(Image);
            if (Imgdata == null)
                return null;

            return "Android imgdata (" + Imgdata.NumFiles + " images)";
        }
    }
}
