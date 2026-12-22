using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>D-Link DWR-956 release image (LZMA kernel + raw SquashFS). Read-only.</summary>
    public sealed class NyaFsDwr956Plugin : CompositeImagePlugin
    {
        public override string Description => "D-Link DWR-956 release image (LZMA kernel + raw SquashFS). Read-only.";

        public NyaFsDwr956Plugin() : base("image.dlink-rtl", "dlink-rtl")
        {
        }

        public override string DisplayName => "D-Link RTL LZMA release";
        public override string[] Aliases => new[] { "dlink-rtl", "dlink-lzma", "dwr956", "dwr-956", "dwr953", "dwr-953" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;
        public override bool DetectBeforeCompression => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private Dwr956Image CacheImage;

        private Dwr956Image Parse(ImageData Image)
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

                Dwr956Image Parsed = null;
                try
                {
                    Parsed = Dwr956Image.TryParse(Image.ReadArray(0, Image.Length));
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
            var Dwr = Parse(Image);
            if (Dwr == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            if (Dwr.Kernel != null && Dwr.Kernel.Length > 0)
                Result.Add(new ContainedImage("kernel.bin", ImageKind.Unknown, null,
                    -1, Dwr.Kernel.Length, Dwr.Kernel, CompressionType.IH_COMP_NONE, null,
                    "D-Link LZMA kernel payload"));
            if (Dwr.Rootfs != null && Dwr.Rootfs.Length > 0)
                Result.Add(new ContainedImage("rootfs", ImageKind.Unknown, null,
                    -1, Dwr.Rootfs.Length, Dwr.Rootfs, CompressionType.IH_COMP_NONE, null,
                    "D-Link raw SquashFS rootfs"));
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Dwr = Parse(Image);
            if (Dwr == null)
                yield break;

            yield return new KeyValuePair<string, string>("kernel-size", Dwr.Kernel.Length.ToString());
            yield return new KeyValuePair<string, string>("rootfs-offset", "0x" + Dwr.RootfsOffset.ToString("x"));
            yield return new KeyValuePair<string, string>("rootfs-size", Dwr.Rootfs.Length.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Dwr = Parse(Image);
            if (Dwr == null)
                return null;

            return "D-Link RTL LZMA release (kernel " + Dwr.Kernel.Length + ", rootfs " + Dwr.Rootfs.Length + " bytes)";
        }
    }
}
