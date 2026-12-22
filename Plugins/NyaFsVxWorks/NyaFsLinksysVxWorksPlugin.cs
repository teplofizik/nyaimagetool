using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsVxWorks
{
    /// <summary>
    /// Linksys VxWorks firmware image (WRT54G/GS v5-v6). Read-only: the checksum is
    /// verified and reported but never rebuilt.
    /// </summary>
    public class NyaFsLinksysVxWorksPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Linksys VxWorks firmware image (WRT54G/GS v5-v6). Read-only: the checksum is verified and reported but " +
            "never rebuilt.";

        public NyaFsLinksysVxWorksPlugin() : base("image.linksys-vxworks", "linksys-vxworks")
        {
        }

        public override string DisplayName => "Linksys VxWorks firmware";
        public override string[] Aliases => new[] { "wrt54g-vxworks", "vxworks-linksys" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => true;
        public override bool SupportChildDrop => true;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private LinksysVxWorksImage CacheImage;

        private LinksysVxWorksImage Parse(ImageData Image)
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

                var Parsed = LinksysVxWorksImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => LinksysVxWorksImage.Detect(Image);

        public override byte[] Build(BaseImageBlob Blob, out string Error) =>
            new LinksysVxWorksWriter().Build(Blob, out Error);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var File in Firmware.Files)
            {
                if (File.Size <= 0)
                    continue;

                byte[] Content = null;
                ImageData Window = null;
                if (File.Size <= 64L * 1024 * 1024)
                    Content = Image.ReadArray(File.Offset, File.Size);
                else
                    Window = Image.Window(File.Offset, File.Size, File.Name);

                Result.Add(new ContainedImage(File.Name, ImageKind.Unknown, null,
                    File.Offset, File.Size, Content, CompressionType.IH_COMP_NONE, null,
                    "type " + File.Id + (File.Trailing ? " (trailing)" : ""), null,
                    false, false, (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("code-pattern", Firmware.CodePattern);
            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("vendor", Firmware.Vendor);
            yield return new KeyValuePair<string, string>("header-size", Firmware.HeaderLength.ToString());
            yield return new KeyValuePair<string, string>("build-date",
                Firmware.Year.ToString("00") + "-" + Firmware.Month.ToString("00") + "-" + Firmware.Day.ToString("00"));
            yield return new KeyValuePair<string, string>("checksum", "0x" + Firmware.Checksum.ToString("x8"));
            yield return new KeyValuePair<string, string>("checksum-ok", Firmware.ChecksumValid ? "yes" : "no");
            yield return new KeyValuePair<string, string>("files", Firmware.Files.Length.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "Linksys VxWorks firmware (" + Firmware.Model + ", " +
                Firmware.Files.Length + " files)";
        }
    }
}
