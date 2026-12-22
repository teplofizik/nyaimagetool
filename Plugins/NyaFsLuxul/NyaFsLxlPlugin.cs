using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsLuxul
{
    /// <summary>
    /// Luxul `LXL#` firmware: header + payload image + D# certificate/signature
    /// blobs. Read-only.
    /// </summary>
    public sealed class NyaFsLxlPlugin : CompositeImagePlugin
    {
        public override string Description => "Luxul `LXL#` firmware: header + payload image + D# certificate/signature blobs. Read-only.";

        public NyaFsLxlPlugin() : base("image.lxl", "lxl")
        {
        }

        public override string DisplayName => "Luxul LXL firmware";
        public override string[] Aliases => new[] { "lxl", "luxul", "LXL#" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private LxlImage CacheImage;

        private LxlImage Parse(ImageData Image)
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

                LxlImage Parsed = null;
                try
                {
                    if ((Image.Length >= LxlImage.MinHeaderSize) && (Image.Length <= LxlImage.MaxSize))
                    {
                        var Head = Image.ReadArray(0, 44);
                        if (LxlImage.HasSignature(Head))
                            Parsed = LxlImage.TryParse(Image.ReadArray(0, Image.Length));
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

            var Result = new List<ContainedImage>
            {
                new ContainedImage("image", ImageKind.Unknown, null,
                    Firmware.PayloadOffset, Firmware.PayloadSize, null,
                    CompressionType.IH_COMP_NONE, null,
                    "LXL firmware payload", null,
                    false, false, Image.Window(Firmware.PayloadOffset, Firmware.PayloadSize))
            };

            foreach (var Blob in Firmware.Blobs)
            {
                var Name = Blob.Type == 1 ? "certificate" : Blob.Type == 2 ? "signature" : $"blob{Blob.Type}";
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Blob.Offset, Blob.Length, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"LXL D# blob type {Blob.Type}", null,
                    false, false, Image.Window(Blob.Offset, Blob.Length)));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("header", Firmware.HeaderLength.ToString());
            yield return new KeyValuePair<string, string>("payload", $"0x{Firmware.PayloadOffset:x}+0x{Firmware.PayloadSize:x}");
            yield return new KeyValuePair<string, string>("flags", $"0x{Firmware.Flags:x}" + (Firmware.IsLuxul ? " (luxul)" : ""));
            if (!String.IsNullOrEmpty(Firmware.Board))
                yield return new KeyValuePair<string, string>("board", Firmware.Board);
            if (Firmware.Release != null)
                yield return new KeyValuePair<string, string>("release",
                    $"{Firmware.Release[0]}.{Firmware.Release[1]}.{Firmware.Release[2]}.{Firmware.Release[3]}");
            if (Firmware.Blobs.Length > 0)
            {
                var Names = new List<string>();
                foreach (var Blob in Firmware.Blobs)
                    Names.Add(Blob.Type.ToString());
                yield return new KeyValuePair<string, string>("blobs", String.Join(",", Names));
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Board = String.IsNullOrEmpty(Firmware.Board) ? "" : $" {Firmware.Board}";
            return $"Luxul LXL v{Firmware.Version}{Board} (payload {Firmware.PayloadSize} bytes, " +
                $"{Firmware.Blobs.Length} blobs)";
        }
    }
}
