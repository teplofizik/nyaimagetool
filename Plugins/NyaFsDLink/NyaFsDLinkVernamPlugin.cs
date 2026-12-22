using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link camera Vernam-encrypted firmware (DCS-2130/2230/3710/3716/6511/
    /// 6616/6815/6818/DVS-210/DVS-310 and rebranded Eneo/Appro/Level1 cameras).
    /// Read-only; decrypted MTD sections are exposed as children.
    /// </summary>
    public sealed class NyaFsDLinkVernamPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link camera Vernam-encrypted firmware (DCS-2130/2230/3710/3716/6511/ 6616/6815/6818/DVS-210/DVS-310 and " +
            "rebranded Eneo/Appro/Level1 cameras). Read-only; decrypted MTD sections are exposed as children.";

        public NyaFsDLinkVernamPlugin() : base("image.dlink-vernam", "dlink-vernam")
        {
        }

        public override string DisplayName => "D-Link camera Vernam firmware";
        public override string[] Aliases => new[]
        {
            "dlink-vernam", "dlink-camera-vernam", "dcs-vernam", "vernam-camera", "decode-fw"
        };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkVernamImage CacheImage;

        private DLinkVernamImage Parse(ImageData Image)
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

                DLinkVernamImage Parsed = null;
                try
                {
                    Parsed = DLinkVernamImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Section in Firmware.Sections)
            {
                var Name = "mtd" + Section.Mtd;
                var Suffix = 2;
                while (!Used.Add(Name))
                    Name = "mtd" + Section.Mtd + "_" + (Suffix++);

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                    Section.Data.Length, Section.Data, CompressionType.IH_COMP_NONE, null,
                    $"D-Link camera MTD{Section.Mtd} ({Section.TypeName}, flash offset 0x{(ulong)Section.Offset * 0x4000:x})"));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("machine-code", $"0x{Firmware.MachineCode:x4}");
            yield return new KeyValuePair<string, string>("scramble", $"0x{Firmware.Scramble:x4}");
            yield return new KeyValuePair<string, string>("checksum", $"0x{Firmware.Checksum:x4}");
            yield return new KeyValuePair<string, string>("header-blocks", Firmware.HeaderBlocks.ToString());
            yield return new KeyValuePair<string, string>("declared-size", Firmware.DeclaredSize.ToString());
            yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());

            foreach (var Section in Firmware.Sections)
                yield return new KeyValuePair<string, string>("section" + Section.Index,
                    $"mtd={Section.Mtd} type={Section.TypeName} size={Section.Size} offset=0x{(ulong)Section.Offset * 0x4000:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"D-Link camera Vernam firmware (machine 0x{Firmware.MachineCode:x4}, " +
                $"scramble 0x{Firmware.Scramble:x4}, {Firmware.Sections.Length} MTD sections)";
        }
    }
}
