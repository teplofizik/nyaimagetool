using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsTpLinkEn75xx
{
    /// <summary>
    /// TP-Link / EcoNet EN75xx (TrendChip) DSL/GPON firmware. Read-only: the
    /// vendor header/checksums are not rebuilt.
    /// </summary>
    public class NyaFsTpLinkEn75xxPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "TP-Link / EcoNet EN75xx (TrendChip) DSL/GPON firmware. Read-only: the vendor header/checksums are not " +
            "rebuilt.";

        public NyaFsTpLinkEn75xxPlugin() : base("image.tplink-en75xx", "tplink-en75xx")
        {
        }

        public override string DisplayName => "TP-Link EN75xx (EcoNet) firmware";
        public override string[] Aliases => new[] { "en75xx", "tplink-gpon", "tplink-dsl", "tplink-vx" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 105;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private TpLinkEn75xxImage CacheImage;

        private TpLinkEn75xxImage Parse(ImageData Image)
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

                var Parsed = TpLinkEn75xxImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => TpLinkEn75xxImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Part in Firmware.Partitions)
            {
                if (Part.Size <= 0)
                    continue;

                byte[] Content = null;
                ImageData Window = null;
                if (Part.Size <= 64L * 1024 * 1024)
                    Content = Image.ReadArray(Part.Offset, Part.Size);
                else
                    Window = Image.Window(Part.Offset, Part.Size, Part.Name);

                Result.Add(new ContainedImage(Part.Name, Part.Kind, null,
                    Part.Offset, Part.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Part.Type, null,
                    false, false,
                    (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("magic", "0x03000003");
            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    Part.Type + " @0x" + Part.Offset.ToString("x") + " " + Part.Size + " bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Types = new List<string>();
            foreach (var Part in Firmware.Partitions)
                Types.Add(Part.Type);

            return "TP-Link EN75xx firmware (" + String.Join(", ", Types) + ")";
        }
    }
}
