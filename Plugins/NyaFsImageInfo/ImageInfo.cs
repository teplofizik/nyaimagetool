using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsImageInfo
{
    /// <summary>
    /// Header-only image metadata (JPEG/PNG/GIF/BMP/TIFF/WebP/HEIF/AVIF).
    /// No pixel decoding, no thumbnails and no format conversion.
    /// </summary>
    public sealed class ImageInfo
    {
        public bool Correct;
        public string Format = "";
        public string Mime = "";
        public uint Width;
        public uint Height;
        public int BitDepth;
        public string Color = "";
        public string Compression = "";
        public int Frames = 1;
        public bool HasAlpha;
        public bool Progressive;
        public bool HasExif;
        public bool HasIcc;
        public bool HasXmp;
        public int? Orientation;
        public string Make;
        public string Model;
        public string Lens;
        public string Software;
        public string DateTime;
        public string DateTimeOriginal;
        public string Comment;
        public string Brand;
        public double? ExposureTime;
        public double? FNumber;
        public double? Iso;
        public double? FocalLength;
        public double? GpsLatitude;
        public double? GpsLongitude;
        public readonly Dictionary<string, string> Text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static ImageInfo TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 8))
                return null;

            ImageInfo Result = null;
            if (ImageInfoParsers.TryJpeg(Data, out Result)) return Result;
            if (ImageInfoParsers.TryPng(Data, out Result)) return Result;
            if (ImageInfoParsers.TryGif(Data, out Result)) return Result;
            if (ImageInfoParsers.TryBmp(Data, out Result)) return Result;
            if (ImageInfoParsers.TryTiff(Data, out Result)) return Result;
            if (ImageInfoParsers.TryWebP(Data, out Result)) return Result;
            if (ImageInfoParsers.TryHeif(Data, out Result)) return Result;
            return null;
        }

        public string Description
        {
            get
            {
                var Text = new StringBuilder(Format);
                if ((Width > 0) && (Height > 0))
                    Text.Append(' ').Append(Width).Append('x').Append(Height);
                if (!String.IsNullOrEmpty(Color))
                    Text.Append(", ").Append(Color);
                if (!String.IsNullOrEmpty(Compression))
                    Text.Append(", ").Append(Compression);
                if (Frames > 1)
                    Text.Append(", ").Append(Frames).Append(" frames");
                if (Progressive)
                    Text.Append(", progressive");
                return Text.ToString();
            }
        }
    }
}
