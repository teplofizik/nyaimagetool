using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>D-Link DWR-921 uImage + raw SquashFS release. Read-only.</summary>
    public sealed class NyaFsDwr921Plugin : CompositeImagePlugin
    {
        public override string Description => "D-Link DWR-921 uImage + raw SquashFS release. Read-only.";

        public NyaFsDwr921Plugin() : base("image.dlink-dwr921", "dlink-dwr921")
        {
        }

        public override string DisplayName => "D-Link DWR-921 release";
        public override string[] Aliases => new[] { "dwr921", "dwr-921", "dlink-dwr921" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private Dwr921Image CacheImage;

        private Dwr921Image Parse(ImageData Image)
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

                Dwr921Image Parsed = null;
                try
                {
                    Parsed = Dwr921Image.TryParse(Image.ReadArray(0, Image.Length));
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
            if ((Dwr.KernelImage != null) && (Dwr.KernelImage.Length > 0))
                Result.Add(new ContainedImage("kernel", ImageKind.Unknown, null,
                    -1, Dwr.KernelImage.Length, Dwr.KernelImage, CompressionType.IH_COMP_NONE, null,
                    "DWR-921 uImage kernel"));
            if ((Dwr.Rootfs != null) && (Dwr.Rootfs.Length > 0))
                Result.Add(new ContainedImage("rootfs", ImageKind.Unknown, null,
                    -1, Dwr.Rootfs.Length, Dwr.Rootfs, CompressionType.IH_COMP_NONE, null,
                    "DWR-921 raw SquashFS rootfs"));
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Dwr = Parse(Image);
            if (Dwr == null)
                yield break;

            yield return new KeyValuePair<string, string>("name", Dwr.Name);
            yield return new KeyValuePair<string, string>("payload-size", Dwr.PayloadSize.ToString());
            yield return new KeyValuePair<string, string>("load-address", "0x" + Dwr.LoadAddress.ToString("x8"));
            yield return new KeyValuePair<string, string>("entry-point", "0x" + Dwr.EntryPoint.ToString("x8"));
            yield return new KeyValuePair<string, string>("kernel-compression", Dwr.CompressionName);
            yield return new KeyValuePair<string, string>("rootfs-offset", "0x" + Dwr.RootfsOffset.ToString("x"));
            yield return new KeyValuePair<string, string>("rootfs-size", Dwr.Rootfs.Length.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Dwr = Parse(Image);
            if (Dwr == null)
                return null;

            return "D-Link DWR-921 (" + Dwr.Name + ", kernel " + Dwr.CompressionName +
                ", rootfs " + Dwr.Rootfs.Length + " bytes)";
        }
    }
}
