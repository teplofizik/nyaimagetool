using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsGoldshell
{
    /// <summary>
    /// Goldshell `.cpb` and `.ius` firmware reader. Read-only; CPB unwraps the
    /// gzip tar (`firmware.ius` + signature), IUS exposes its sections
    /// (bootloaders, uImages, SquashFS rootfs, boot scripts).
    /// </summary>
    public sealed class NyaFsGoldshellPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Goldshell `.cpb` and `.ius` firmware reader. Read-only; CPB unwraps the gzip tar (`firmware.ius` + " +
            "signature), IUS exposes its sections (bootloaders, uImages, SquashFS rootfs, boot scripts).";

        public NyaFsGoldshellPlugin() : base("image.goldshell", "goldshell")
        {
        }

        public override string DisplayName => "Goldshell CPB/IUS firmware";
        public override string[] Aliases => new[]
        {
            "goldshell", "cpb", "ius", "goldshell-cpb", "goldshell-ius"
        };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override string[] Extensions => new[] { ".cpb", ".ius" };
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private GoldshellFirmwareImage CacheImage;

        private GoldshellFirmwareImage Parse(ImageData Image)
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

                GoldshellFirmwareImage Parsed = null;
                try
                {
                    Parsed = GoldshellFirmwareImage.TryParse(Image);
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
            if (Firmware.Kind == GoldshellFirmwareImage.FormatKind.Cpb)
            {
                var Entries = Firmware.ReadCpbTar(Image);
                foreach (var Entry in Entries)
                {
                    var Name = UniqueName(Entry.Name, Used);
                    Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                        Entry.Data.Length, Entry.Data, CompressionType.IH_COMP_NONE, null,
                        $"Goldshell CPB tar entry {Entry.Name}"));
                }
                return Result.ToArray();
            }

            foreach (var Sec in Firmware.Sections)
            {
                var Name = UniqueName(Sec.Name, Used);
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Sec.Offset, Sec.Size, null, CompressionType.IH_COMP_NONE, null,
                    Sec.Description, null, false, false,
                    Image.Window(Sec.Offset, Sec.Size, "")));
            }
            return Result.ToArray();
        }

        private static string UniqueName(string Name, HashSet<string> Used)
        {
            var Result = Name;
            var Suffix = 2;
            while (!Used.Add(Result))
            {
                var Dot = Result.LastIndexOf('.');
                Result = (Dot > 0)
                    ? Result.Substring(0, Dot) + "_" + Suffix + Result.Substring(Dot)
                    : Result + "_" + Suffix;
                Suffix++;
            }
            return Result;
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            if (Firmware.Kind == GoldshellFirmwareImage.FormatKind.Cpb)
            {
                yield return new KeyValuePair<string, string>("layout", "goldshell-cpb");
                yield return new KeyValuePair<string, string>("file-name", Firmware.FileName);
                yield return new KeyValuePair<string, string>("gzip-size", Firmware.GzipSize.ToString());
                yield return new KeyValuePair<string, string>("trailer-size", Firmware.TrailerSize.ToString());
            }
            else
            {
                yield return new KeyValuePair<string, string>("layout", "goldshell-ius");
                yield return new KeyValuePair<string, string>("version", Firmware.Version);
                yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());
                for (var I = 0; I < Firmware.Sections.Length; I++)
                {
                    var Sec = Firmware.Sections[I];
                    yield return new KeyValuePair<string, string>("section" + I,
                        $"{Sec.Name} kind={Sec.Kind} offset=0x{Sec.Offset:x} size={Sec.Size}");
                }
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            if (Firmware.Kind == GoldshellFirmwareImage.FormatKind.Cpb)
                return $"Goldshell CPB firmware '{Firmware.FileName}' ({Firmware.GzipSize} bytes gzip, trailer {Firmware.TrailerSize} bytes)";

            return $"Goldshell IUS firmware {Firmware.Version} ({Firmware.Sections.Length} sections)";
        }
    }
}
