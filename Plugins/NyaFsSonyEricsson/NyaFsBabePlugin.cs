using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsSonyEricsson
{
    /// <summary>
    /// Sony Ericsson BABE firmware (`.mbn` / `.fbn`): the header is followed by
    /// blocks with load addresses. Each block is exposed as a lazy child
    /// (`blk_<address>`), so code and the semcfs image can be extracted
    /// individually. Read-only.
    /// </summary>
    public sealed class NyaFsBabePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Sony Ericsson BABE firmware (`.mbn` / `.fbn`): the header is followed by blocks with load addresses. Each " +
            "block is exposed as a lazy child (`blk_ `), so code and the semcfs image can be extracted individually. " +
            "Read-only.";

        public NyaFsBabePlugin() : base("image.babe", "babe")
        {
        }

        public override string DisplayName => "Sony Ericsson BABE firmware";
        public override string[] Aliases => new[] { "babe", "se-babe", "se-mbn", "se-fbn", "sony-ericsson" };
        public override string[] Extensions => new[] { ".mbn", ".fbn" };
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BabeImage CacheImage;
        private BabeImage CacheSegmentFirmware;
        private byte[] CacheSegment;

        private BabeImage Parse(ImageData Image)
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

                BabeImage Parsed = null;
                try
                {
                    if ((Image.Length >= 0x380) && (Image.Length <= BabeImage.MaxSize))
                        Parsed = BabeImage.TryParse(Image.ReadArray(0, Image.Length));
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

        private byte[] GetSemcfsSegment(BabeImage Firmware)
        {
            lock (CacheLock)
            {
                if (ReferenceEquals(CacheSegmentFirmware, Firmware))
                    return CacheSegment;

                byte[] Segment = null;
                try
                {
                    Segment = Firmware.TryBuildSemcfsSegment();
                }
                catch
                {
                    Segment = null;
                }

                CacheSegmentFirmware = Firmware;
                CacheSegment = Segment;

                return Segment;
            }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var Block in Firmware.Blocks)
            {
                var Name = $"blk_{Block.Address:x8}";
                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Block.Offset, Block.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"BABE block @0x{Block.Address:x8}", null,
                    false, false, Image.Window(Block.Offset, Block.Size, "")));
            }

            // DB2020 FS payloads are a map-based semcfs image spread over many
            // blocks. Rebuild the dense segment and let image.semcfs expose the
            // FAT partitions. Kept after the blocks so the real root filesystem
            // wins over accidental FAT signatures inside single block windows.
            var Segment = GetSemcfsSegment(Firmware);
            if (Segment != null)
            {
                Used.Add("semcfs");
                Result.Add(new ContainedImage("semcfs", ImageKind.Unknown, null,
                    0, Segment.Length, null,
                    CompressionType.IH_COMP_NONE, null,
                    "semcfs raw filesystem segment", null,
                    false, false, new ImageData(Segment, "")));
            }

            return Result.ToArray();
        }

        private static string PlatformName(uint Platform) => Platform switch
        {
            0x00000200 => "DB3150",
            0x00010000 => "DB2000",
            0x00100000 => "DB2010",
            0x10000000 => "DB2020",
            _ => "unknown"
        };

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("color", (Firmware.Color == 0) ? "red" : $"0x{Firmware.Color:x}");
            yield return new KeyValuePair<string, string>("platform", $"{PlatformName(Firmware.Platform)} (0x{Firmware.Platform:x8})");
            yield return new KeyValuePair<string, string>("cid", $"0x{Firmware.Cid:x}");
            yield return new KeyValuePair<string, string>("header-size", Firmware.HeaderSize.ToString());
            yield return new KeyValuePair<string, string>("blocks", Firmware.Blocks.Length.ToString());

            for (var I = 0; (I < Firmware.Blocks.Length) && (I < 8); I++)
            {
                var Block = Firmware.Blocks[I];
                yield return new KeyValuePair<string, string>($"block{I}",
                    $"address=0x{Block.Address:x8} size={Block.Size}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Sony Ericsson BABE v{Firmware.Version} ({Firmware.Blocks.Length} blocks)";
        }
    }
}
