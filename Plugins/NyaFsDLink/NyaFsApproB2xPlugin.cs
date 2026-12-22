using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// Appro/D-Link B2X encrypted firmware (DNR-202L and Appro DMS/LC/NVR/PVR
    /// cameras). Read-only; decrypted UPDATE_SECTION entries are exposed by
    /// their stored file names.
    /// </summary>
    public sealed class NyaFsApproB2xPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Appro/D-Link B2X encrypted firmware (DNR-202L and Appro DMS/LC/NVR/PVR cameras). Read-only; decrypted " +
            "UPDATE_SECTION entries are exposed by their stored file names.";

        public NyaFsApproB2xPlugin() : base("image.appro-b2x", "appro-b2x")
        {
        }

        public override string DisplayName => "Appro/D-Link B2X firmware";
        public override string[] Aliases => new[] { "appro-b2x", "b2x", "dlink-b2x", "dnr-202l" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 118;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private ApproB2xImage CacheImage;

        private ApproB2xImage Parse(ImageData Image)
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

                ApproB2xImage Parsed = null;
                try
                {
                    Parsed = ApproB2xImage.TryParse(Image.ReadArray(0, Image.Length));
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
                var Name = Section.FileName;
                var Suffix = 2;
                while (!Used.Add(Name))
                {
                    var Dot = Section.FileName.LastIndexOf('.');
                    Name = (Dot > 0)
                        ? Section.FileName.Substring(0, Dot) + "_" + Suffix + Section.FileName.Substring(Dot)
                        : Section.FileName + "_" + Suffix;
                    Suffix++;
                }

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                    Section.Data.Length, Section.Data, CompressionType.IH_COMP_NONE, null,
                    $"Appro B2X section {Section.Index} ({Section.FileName}, flash offset 0x{Section.Offset:x}, " +
                    $"group {Section.Group}, flags 0x{Section.Flags:x2})"));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("machine-code", $"0x{Firmware.MachineCode:x4}");
            yield return new KeyValuePair<string, string>("base", $"0x{Firmware.Base:x8}");
            yield return new KeyValuePair<string, string>("checksum", $"0x{Firmware.Checksum:x4}");
            yield return new KeyValuePair<string, string>("type", $"0x{Firmware.Type:x4}");
            yield return new KeyValuePair<string, string>("reserved", $"0x{Firmware.Reserved:x8}");
            yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());
            foreach (var Section in Firmware.Sections)
                yield return new KeyValuePair<string, string>("section" + Section.Index,
                    $"file={Section.FileName} shift=0x{Section.Shift:x} offset=0x{Section.Offset:x} size={Section.Size}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Appro/D-Link B2X firmware ({Firmware.Model}, 0x{Firmware.MachineCode:x4}, " +
                $"{Firmware.Sections.Length} sections)";
        }
    }
}
