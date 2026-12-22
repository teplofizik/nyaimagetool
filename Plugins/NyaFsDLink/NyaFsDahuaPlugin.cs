using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// Dahua IP camera/NVR firmware ("DH" + ZIP) read-only plugin. Entries are
    /// exposed as children (uImages are detected recursively by the pipeline).
    /// </summary>
    public sealed class NyaFsDahuaPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Dahua IP camera/NVR firmware (\"DH\" + ZIP) read-only plugin. Entries are exposed as children (uImages" +
            "are detected recursively by the pipeline).";

        public NyaFsDahuaPlugin() : base("image.dahua", "dahua")
        {
        }

        public override string DisplayName => "Dahua camera firmware";
        public override string[] Aliases => new[] { "dahua", "dahua-firmware", "dahua-zip", "dh" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DahuaFirmwareImage CacheImage;

        private DahuaFirmwareImage Parse(ImageData Image)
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

                DahuaFirmwareImage Parsed = null;
                try
                {
                    Parsed = DahuaFirmwareImage.TryParse(Image.ReadArray(0, Image.Length));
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
            foreach (var File in Firmware.Files)
            {
                var Name = File.Name;
                var Suffix = 2;
                while (!Used.Add(Name))
                {
                    var Dot = Name.LastIndexOf('.');
                    Name = (Dot > 0)
                        ? Name.Substring(0, Dot) + "_" + Suffix + Name.Substring(Dot)
                        : Name + "_" + Suffix;
                    Suffix++;
                }

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                    File.Data.Length, File.Data, CompressionType.IH_COMP_NONE, null,
                    "Dahua firmware ZIP entry " + File.Name));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("files", Firmware.NumFiles.ToString());
            foreach (var File in Firmware.Files)
                yield return new KeyValuePair<string, string>("file:" + File.Name, File.Data.Length.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Dahua firmware ZIP ({Firmware.NumFiles} entries)";
        }
    }
}
