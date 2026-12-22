using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>
    /// Android dynamic-partition container (`super.img`). Exposes every logical
    /// partition as a child. Read-only.
    /// </summary>
    public class NyaFsSuperPlugin : CompositeImagePlugin
    {
        public override string Description => "Android dynamic-partition container (`super.img`). Exposes every logical partition as a child. Read-only.";

        public NyaFsSuperPlugin() : base("image.super", "super")
        {
        }

        public override string DisplayName => "Android super image (dynamic partitions)";
        public override string[] Aliases => new[] { "android-super", "lpm", "dynamic-partitions" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 105;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AndroidSuperImage CacheImage;

        private AndroidSuperImage Parse(ImageData Image)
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

                var Parsed = AndroidSuperImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => AndroidSuperImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Super = Parse(Image);
            if (Super == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Partition in Super.Partitions)
            {
                if (!Partition.Supported || (Partition.Size <= 0))
                    continue;

                var Content = Super.GetContent(Partition, out var Window);
                var Description = "group " + Partition.GroupIndex + ", " + Partition.Size + " bytes";
                if (Partition.Disabled)
                    Description += " (disabled)";

                Result.Add(new ContainedImage(Partition.Name, ImageKind.Unknown, null,
                    -1, Partition.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false, (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Super = Parse(Image);
            if (Super == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Super.MajorVersion + "." + Super.MinorVersion);
            yield return new KeyValuePair<string, string>("slots", Super.MetadataSlotCount.ToString());
            yield return new KeyValuePair<string, string>("block-size", Super.LogicalBlockSize.ToString());
            yield return new KeyValuePair<string, string>("metadata-max", Super.MetadataMaxSize.ToString());
            yield return new KeyValuePair<string, string>("first-logical-sector", Super.FirstLogicalSector.ToString());
            if (Super.BlockDeviceName.Length > 0)
                yield return new KeyValuePair<string, string>("block-device", Super.BlockDeviceName);
            yield return new KeyValuePair<string, string>("block-device-size", Super.BlockDeviceSize.ToString());
            yield return new KeyValuePair<string, string>("groups", Super.Groups.Length.ToString());

            foreach (var Partition in Super.Partitions)
            {
                var Text = Partition.Size + " bytes, group " + Partition.GroupIndex;
                if (!Partition.Supported)
                    Text += " (unsupported extents)";
                if (Partition.Disabled)
                    Text += " (disabled)";
                yield return new KeyValuePair<string, string>(Partition.Name, Text);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Super = Parse(Image);
            if (Super == null)
                return null;

            return "Android super v" + Super.MajorVersion + "." + Super.MinorVersion +
                " (" + Super.Partitions.Length + " partitions, " + Super.Groups.Length + " groups)";
        }
    }
}
