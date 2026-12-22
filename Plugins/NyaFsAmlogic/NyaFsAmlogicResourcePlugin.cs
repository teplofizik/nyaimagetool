using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAmlogic
{
    /// <summary>
    /// Amlogic resource image (`AML_RES!`), used for logos and bootup pictures.
    /// Each entry is exposed as a child (usually BMP/JPEG). Read-only.
    /// </summary>
    public class NyaFsAmlogicResourcePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Amlogic resource image (`AML_RES!`), used for logos and bootup pictures. Each entry is exposed as a child " +
            "(usually BMP/JPEG). Read-only.";

        public NyaFsAmlogicResourcePlugin() : base("image.amlogic-res", "amlogic-res")
        {
        }

        public override string DisplayName => "Amlogic resource image";
        public override string[] Aliases => new[] { "aml-res", "amlogic-resource", "aml-resource" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 105;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AmlogicResourceImage CacheImage;

        private AmlogicResourceImage Parse(ImageData Image)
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

                var Parsed = AmlogicResourceImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => AmlogicResourceImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Res = Parse(Image);
            if (Res == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Item in Res.Items)
            {
                var Content = Image.ReadArray(Item.DataStart, Item.Size);
                Result.Add(new ContainedImage(Item.Name, ImageKind.Unknown, null,
                    Item.DataStart, Item.Size, Content,
                    CompressionType.IH_COMP_NONE, null,
                    "resource item " + Item.Index + " (type " + Item.Type + ")")); 
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Res = Parse(Image);
            if (Res == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Res.Version.ToString());
            yield return new KeyValuePair<string, string>("image-size", Res.ImageSize.ToString());
            yield return new KeyValuePair<string, string>("items", Res.ItemCount.ToString());
            yield return new KeyValuePair<string, string>("alignment", Res.Alignment.ToString());

            foreach (var Item in Res.Items)
                yield return new KeyValuePair<string, string>(Item.Name,
                    Item.Size + " bytes @0x" + Item.DataOffset.ToString("x") +
                    ", type " + Item.Type + ", compression " + Item.Compression);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Res = Parse(Image);
            if (Res == null)
                return null;

            return "Amlogic resource image (" + Res.Items.Length + " items, " + Res.ImageSize + " bytes)";
        }
    }
}
