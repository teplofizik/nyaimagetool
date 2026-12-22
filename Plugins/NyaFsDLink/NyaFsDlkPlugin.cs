using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link DLK6 section container (DIR-140L/506L/510L/640L, early DWR-921).
    /// Read-only: the kernel section is vendor-compressed, the filesystem
    /// sections are plain SquashFS images that the core reader handles.
    /// </summary>
    public sealed class NyaFsDlkPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link DLK6 section container (DIR-140L/506L/510L/640L, early DWR-921). Read-only: the kernel section is " +
            "vendor-compressed, the filesystem sections are plain SquashFS images that the core reader handles.";

        public NyaFsDlkPlugin() : base("image.dlink-dlk", "dlink-dlk")
        {
        }

        public override string DisplayName => "D-Link DLK6 firmware";
        public override string[] Aliases => new[] { "dlink-dlk", "dlk6", "dlk" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DlkImage CacheImage;

        private DlkImage Parse(ImageData Image)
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

                DlkImage Parsed;
                try
                {
                    Parsed = DlkImage.TryParse(Image.ReadArray(0, Image.Length));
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

            var Raw = Image.ReadArray(0, Image.Length);
            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>();

            foreach (var Section in Firmware.Sections)
            {
                if ((Section.PayloadSize <= 0) || ((long)Section.PayloadOffset + Section.PayloadSize > Raw.Length))
                    continue;

                var Name = Section.Kind;
                var Suffix = 2;
                while (!Used.Add(Name))
                    Name = Section.Kind + (Suffix++);

                var Data = new byte[Section.PayloadSize];
                Buffer.BlockCopy(Raw, Section.PayloadOffset, Data, 0, Section.PayloadSize);

                var Description = $"DLK6 {Section.TypeName} section {Section.Index}" +
                    (Section.Wrapped ? $", wrapped, crc32 0x{Section.Crc:x8}" : "");

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Section.PayloadOffset, Section.PayloadSize, Data,
                    CompressionType.IH_COMP_NONE, null, Description));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("signature", Firmware.Signature);
            yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());

            foreach (var Section in Firmware.Sections)
            {
                var Key = "section" + Section.Index;
                var Value = $"type={Section.Type}({Section.TypeName}) offset=0x{Section.HeaderOffset:x} " +
                    $"payload=0x{Section.PayloadOffset:x}+0x{Section.PayloadSize:x}" +
                    (Section.Wrapped ? $" wrapped=0x{Section.InnerSize:x} crc=0x{Section.Crc:x8}" : "");
                yield return new KeyValuePair<string, string>(Key, Value);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Kinds = new List<string>();
            foreach (var Section in Firmware.Sections)
                Kinds.Add(Section.Kind + (Section.Wrapped ? "*" : ""));

            return $"D-Link DLK6 {Firmware.Signature} ({Firmware.Sections.Length} sections: " +
                String.Join(", ", Kinds) + ")";
        }
    }
}
