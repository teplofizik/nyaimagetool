using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>Qualcomm/LG BOOTLDR bootloader container. Read-only.</summary>
    public sealed class NyaFsBootldrPlugin : CompositeImagePlugin
    {
        public override string Description => "Qualcomm/LG BOOTLDR bootloader container. Read-only.";

        public NyaFsBootldrPlugin() : base("image.bootldr", "bootldr")
        {
        }

        public override string DisplayName => "Qualcomm/LG BOOTLDR bootloader";
        public override string[] Aliases => new[] { "bootldr", "bootloader", "qualcomm-bootloader", "lg-bootloader", "aboot" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BootldrImage CacheImage;

        private BootldrImage Parse(ImageData Image)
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

                BootldrImage Parsed = null;
                try
                {
                    Parsed = BootldrImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Bootldr = Parse(Image);
            if (Bootldr == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Entry in Bootldr.Entries)
            {
                var Content = Bootldr.GetContent(Entry);
                if ((Content == null) || (Content.Length == 0))
                    continue;

                Result.Add(new ContainedImage(Entry.Name, ImageKind.Unknown, null,
                    -1, Content.Length, Content, CompressionType.IH_COMP_NONE, null,
                    "BOOTLDR image at 0x" + Entry.Offset.ToString("x")));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Bootldr = Parse(Image);
            if (Bootldr == null)
                yield break;

            yield return new KeyValuePair<string, string>("images", Bootldr.NumImages.ToString());
            yield return new KeyValuePair<string, string>("start-offset", "0x" + Bootldr.StartOffset.ToString("x"));
            yield return new KeyValuePair<string, string>("payload-size", Bootldr.PayloadSize.ToString());

            foreach (var Entry in Bootldr.Entries)
                yield return new KeyValuePair<string, string>("image/" + Entry.Name,
                    Entry.Size + " bytes at 0x" + Entry.Offset.ToString("x"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Bootldr = Parse(Image);
            if (Bootldr == null)
                return null;

            return "Qualcomm/LG BOOTLDR (" + Bootldr.NumImages + " images)";
        }
    }
}
