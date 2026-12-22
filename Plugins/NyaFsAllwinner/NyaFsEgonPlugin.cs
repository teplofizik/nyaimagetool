using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAllwinner
{
    /// <summary>
    /// Allwinner eGON `full_img.fex` boot container. Read-only.
    /// </summary>
    public class NyaFsEgonPlugin : CompositeImagePlugin
    {
        public override string Description => "Allwinner eGON `full_img.fex` boot container. Read-only.";

        public NyaFsEgonPlugin() : base("image.egon", "egon")
        {
        }

        public override string DisplayName => "Allwinner eGON boot image";
        public override string[] Aliases => new[] { "sunxi-egon", "boot0", "egon-bt0" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private EgonImage CacheImage;

        private EgonImage Parse(ImageData Image)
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

                var Parsed = EgonImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => EgonImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Egon = Parse(Image);
            if (Egon == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Part in Egon.Partitions)
            {
                if (Part.Size <= 0)
                    continue;

                byte[] Content = null;
                ImageData Window = null;
                if (Part.Size <= 64L * 1024 * 1024)
                    Content = Image.ReadArray(Part.Offset, Part.Size);
                else
                    Window = Image.Window(Part.Offset, Part.Size, Part.Name);

                Result.Add(new ContainedImage(Part.Name, ImageKind.Unknown, null,
                    Part.Offset, Part.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Part.Type, null,
                    false, Part.Type == "egon",
                    (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Egon = Parse(Image);
            if (Egon == null)
                yield break;

            yield return new KeyValuePair<string, string>("branch", "0x" + Egon.Branch.ToString("x8"));
            yield return new KeyValuePair<string, string>("checksum", "0x" + Egon.Checksum.ToString("x8"));
            yield return new KeyValuePair<string, string>("boot0-size", Egon.Boot0Length.ToString());
            yield return new KeyValuePair<string, string>("partitions", Egon.Partitions.Length.ToString());

            foreach (var Part in Egon.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    Part.Type + " @0x" + Part.Offset.ToString("x") + " " + Part.Size + " bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Egon = Parse(Image);
            if (Egon == null)
                return null;

            var Types = new List<string>();
            foreach (var Part in Egon.Partitions)
                Types.Add(Part.Type);
            return "Allwinner eGON (" + String.Join(", ", Types) + ")";
        }
    }
}
