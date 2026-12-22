using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// Tenvis PK2 camera firmware (GM812x/Hi351x/DM365). Read-only; FILE
    /// sections are exposed by their stored paths, CMD sections in options.
    /// </summary>
    public sealed class NyaFsTenvisPk2Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "Tenvis PK2 camera firmware (GM812x/Hi351x/DM365). Read-only; FILE sections are exposed by their stored " +
            "paths, CMD sections in options.";

        public NyaFsTenvisPk2Plugin() : base("image.tenvis-pk2", "tenvis-pk2")
        {
        }

        public override string DisplayName => "Tenvis PK2 camera firmware";
        public override string[] Aliases => new[] { "tenvis-pk2", "tenvis", "pk2", "tenvis-pack" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private TenvisPk2Image CacheImage;

        private TenvisPk2Image Parse(ImageData Image)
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

                TenvisPk2Image Parsed = null;
                try
                {
                    Parsed = TenvisPk2Image.TryParse(Image.ReadArray(0, Image.Length));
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
                if (Section.Kind != "FILE")
                    continue;

                var Name = NormalizeName(Section.Name);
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
                    Section.Data.Length, Section.Data, CompressionType.IH_COMP_NONE, null,
                    "Tenvis PK2 FILE " + Section.Name));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("camera-type", $"{Firmware.CameraType} ({Firmware.CameraName})");
            yield return new KeyValuePair<string, string>("version",
                $"{Firmware.Version[0]}.{Firmware.Version[1]}.{Firmware.Version[2]}.{Firmware.Version[3]}");
            yield return new KeyValuePair<string, string>("creation", Firmware.Creation.ToString());
            yield return new KeyValuePair<string, string>("sections", Firmware.NumSections.ToString());
            foreach (var Section in Firmware.Sections)
                yield return new KeyValuePair<string, string>("section" + Section.Index,
                    $"{Section.Kind} {Section.Name} ({Section.Data.Length} bytes)");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Tenvis PK2 firmware ({Firmware.CameraName}, {Firmware.Sections.Length} " +
                $"sections, version {Firmware.Version[0]}.{Firmware.Version[1]}.{Firmware.Version[2]}.{Firmware.Version[3]})";
        }

        private static string NormalizeName(string Name)
        {
            var Result = Name.Replace('\\', '/').TrimStart('/').TrimEnd('/');
            return (Result.Length == 0) ? "file" : Result;
        }
    }
}
