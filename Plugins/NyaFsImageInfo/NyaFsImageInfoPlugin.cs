using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace NyaFsImageInfo
{
    /// <summary>Image metadata (headers/EXIF only; pixels are never decoded).</summary>
    public sealed class NyaFsImageInfoPlugin : CompositeImagePlugin
    {
        public override string Description => "Image metadata (headers/EXIF only; pixels are never decoded).";

        public NyaFsImageInfoPlugin() : base("image.image-info", "image-info")
        {
        }

        public override string DisplayName => "Image metadata";
        public override string[] Aliases => new[] { "imageinfo", "img-info", "photo", "exif" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 80;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private ImageInfo CacheInfo;

        private ImageInfo Parse(ImageData Image)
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
                    return CacheInfo;

                ImageInfo Parsed = null;
                try
                {
                    Parsed = ImageInfo.TryParse(Image.ReadArray(0, Image.Length));
                }
                catch
                {
                    Parsed = null;
                }

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheInfo = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => Parse(Image) != null;

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Info = Parse(Image);
            if (Info == null)
                yield break;

            yield return new KeyValuePair<string, string>("format", Info.Format);
            yield return new KeyValuePair<string, string>("mime", Info.Mime);
            yield return new KeyValuePair<string, string>("width", Info.Width.ToString());
            yield return new KeyValuePair<string, string>("height", Info.Height.ToString());
            if (Info.BitDepth > 0)
                yield return new KeyValuePair<string, string>("bit-depth", Info.BitDepth.ToString());
            if (!String.IsNullOrEmpty(Info.Color))
                yield return new KeyValuePair<string, string>("color", Info.Color);
            if (!String.IsNullOrEmpty(Info.Compression))
                yield return new KeyValuePair<string, string>("compression", Info.Compression);
            yield return new KeyValuePair<string, string>("frames", Info.Frames.ToString());
            if (Info.HasAlpha)
                yield return new KeyValuePair<string, string>("alpha", "yes");
            if (Info.Progressive)
                yield return new KeyValuePair<string, string>("progressive", "yes");
            if (!String.IsNullOrEmpty(Info.Brand))
                yield return new KeyValuePair<string, string>("brand", Info.Brand);

            if (Info.Orientation.HasValue)
                yield return new KeyValuePair<string, string>("orientation", Info.Orientation.Value.ToString());
            if (!String.IsNullOrEmpty(Info.Make))
                yield return new KeyValuePair<string, string>("camera-make", Info.Make);
            if (!String.IsNullOrEmpty(Info.Model))
                yield return new KeyValuePair<string, string>("camera-model", Info.Model);
            if (!String.IsNullOrEmpty(Info.Lens))
                yield return new KeyValuePair<string, string>("lens", Info.Lens);
            if (!String.IsNullOrEmpty(Info.Software))
                yield return new KeyValuePair<string, string>("software", Info.Software);
            if (!String.IsNullOrEmpty(Info.DateTime))
                yield return new KeyValuePair<string, string>("date-time", Info.DateTime);
            if (!String.IsNullOrEmpty(Info.DateTimeOriginal))
                yield return new KeyValuePair<string, string>("date-time-original", Info.DateTimeOriginal);
            if (Info.ExposureTime.HasValue)
                yield return new KeyValuePair<string, string>("exposure", FormatNumber(Info.ExposureTime.Value) + " s");
            if (Info.FNumber.HasValue)
                yield return new KeyValuePair<string, string>("f-number", "f/" + FormatNumber(Info.FNumber.Value));
            if (Info.Iso.HasValue)
                yield return new KeyValuePair<string, string>("iso", FormatNumber(Info.Iso.Value));
            if (Info.FocalLength.HasValue)
                yield return new KeyValuePair<string, string>("focal-length", FormatNumber(Info.FocalLength.Value) + " mm");
            if (Info.GpsLatitude.HasValue && Info.GpsLongitude.HasValue)
                yield return new KeyValuePair<string, string>("gps",
                    FormatNumber(Info.GpsLatitude.Value) + "," + FormatNumber(Info.GpsLongitude.Value));
            if (Info.HasExif)
                yield return new KeyValuePair<string, string>("exif", "yes");
            if (Info.HasIcc)
                yield return new KeyValuePair<string, string>("icc", "yes");
            if (Info.HasXmp)
                yield return new KeyValuePair<string, string>("xmp", "yes");
            if (!String.IsNullOrEmpty(Info.Comment))
                yield return new KeyValuePair<string, string>("comment", Info.Comment);

            foreach (var Pair in Info.Text)
                yield return new KeyValuePair<string, string>("text/" + Pair.Key, Pair.Value);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Info = Parse(Image);
            return Info?.Description;
        }

        private static string FormatNumber(double Value) =>
            Value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
