using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAmlogic
{
    /// <summary>
    /// Amlogic SD burn firmware image (`*.burn.img`, `aml_sdc_burn`). Exposes all
    /// items; `boot`/`rootfs` are typically Android sparse images and `resource`
    /// is an `AML_RES!` image. Read-only.
    /// </summary>
    public class NyaFsAmlogicBurnPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Amlogic SD burn firmware image (`*.burn.img`, `aml_sdc_burn`). Exposes all items; `boot`/`rootfs` are " +
            "typically Android sparse images and `resource` is an `AML_RES!` image. Read-only.";

        public NyaFsAmlogicBurnPlugin() : base("image.amlogic-burn", "amlogic-burn")
        {
        }

        public override string DisplayName => "Amlogic SD burn image";
        public override string[] Aliases => new[] { "burn", "aml-burn", "aml-sdc-burn", "amlogic-sd" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AmlogicBurnImage CacheImage;

        private AmlogicBurnImage Parse(ImageData Image)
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

                var Parsed = AmlogicBurnImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => AmlogicBurnImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Burn = Parse(Image);
            if (Burn == null)
                return Array.Empty<ContainedImage>();

            const long MaterializeLimit = 64L * 1024 * 1024;
            var Result = new List<ContainedImage>();
            var UsedNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var Item in Burn.Items)
            {
                if (Item.Size <= 0)
                    continue;

                var Name = Burn.ItemName(Item);
                if (!UsedNames.Add(Name))
                {
                    var Suffix = String.IsNullOrEmpty(Item.Command) ? "item" : Item.Command;
                    Name = Name + "." + Suffix;
                    while (!UsedNames.Add(Name))
                        Name += "_";
                }
                byte[] Content = null;
                ImageData Window = null;

                if (Item.Size <= MaterializeLimit)
                {
                    Content = Image.ReadArray(Item.DataOffset, Item.Size);
                }
                else
                {
                    Window = Image.Window(Item.DataOffset, Item.Size, Name);
                }

                var Description = Item.Command + " " + Item.Target +
                    (Item.Flags != 0 ? " flags=0x" + Item.Flags.ToString("x") : "");

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Item.DataOffset, Item.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, Item.Command == "PARTITION",
                    (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Burn = Parse(Image);
            if (Burn == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Burn.Version.ToString());
            yield return new KeyValuePair<string, string>("items", Burn.Items.Length.ToString());
            if (Burn.TotalSize != 0)
                yield return new KeyValuePair<string, string>("total-size", Burn.TotalSize.ToString());

            foreach (var Item in Burn.Items)
            {
                yield return new KeyValuePair<string, string>(
                    Burn.ItemName(Item),
                    Item.Command + " " + Item.Target + " @0x" + Item.Offset.ToString("x") +
                    " " + Item.Size + " bytes");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Burn = Parse(Image);
            if (Burn == null)
                return null;

            return "Amlogic SD burn image v" + Burn.Version + " (" + Burn.Items.Length + " items)";
        }
    }
}
