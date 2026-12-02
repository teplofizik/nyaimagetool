using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsPak
{
    /// <summary>
    /// Reolink / Swann `.pak` firmware. Sections (`loader`, `ext`, `uitron`,
    /// `uboot`, `kernel`, `fs`, ...) are exposed as lazy children, so nested
    /// BCL1/uImage/SquashFS payloads are detected by the usual plugins.
    /// Read-only.
    /// </summary>
    public sealed class NyaFsPakPlugin : CompositeImagePlugin
    {
        public NyaFsPakPlugin() : base("image.pak", "pak")
        {
        }

        public override string DisplayName => "Reolink/Swann PAK firmware";
        public override string[] Aliases => new[] { "reolink", "reolink-pak", "swann", "swann-pak" };
        public override string[] Extensions => new[] { ".pak" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private PakImage CacheImage;

        private PakImage Parse(ImageData Image)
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

                PakImage Parsed = null;
                try
                {
                    if ((Image.Length >= PakImage.HeaderHeader32 + PakImage.SectionSize32) &&
                        (Image.Length <= PakImage.MaxSize))
                    {
                        // 24 bytes for the 64-bit header plus up to 64 records; the
                        // count comes from the first section's start offset.
                        var PrefixLength = Math.Min(Image.Length, 24L + PakImage.MaxSections * (PakImage.SectionSize64 + PakImage.MtdPartSize));
                        Parsed = PakImage.TryParse(Image.ReadArray(0, PrefixLength), Image.Length);
                    }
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

        public override bool DetectImage(ImageData Image)
        {
            if (Image == null)
                return false;

            return Parse(Image) != null;
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var Section in Firmware.Sections)
            {
                if (Section.Length <= 0)
                    continue;

                var Name = Sanitize(Section.Name);
                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                var Description = String.IsNullOrEmpty(Section.Version)
                    ? $"PAK section {Section.Name}"
                    : $"PAK section {Section.Name} ({Section.Version})";

                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Section.Offset, Section.Length, null,
                    CompressionType.IH_COMP_NONE, null,
                    Description, null,
                    false, false, ChildStore(Image, Section.Offset, Section.Length)));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("type", $"0x{Firmware.Type:x}");
            yield return new KeyValuePair<string, string>("word-size", Firmware.Is64 ? "64" : "32");
            yield return new KeyValuePair<string, string>("crc32", $"0x{Firmware.Crc:x8}");
            yield return new KeyValuePair<string, string>("crc32.valid",
                Firmware.CrcChecked ? (Firmware.CrcValid ? "yes" : "no") : "unknown");
            yield return new KeyValuePair<string, string>("header-size", Firmware.HeaderSize.ToString());
            yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());

            for (var I = 0; (I < Firmware.Sections.Length) && (I < 64); I++)
            {
                var Section = Firmware.Sections[I];
                yield return new KeyValuePair<string, string>($"section{I}",
                    $"{Section.Name} offset=0x{Section.Offset:x} size={Section.Length}");
            }

            for (var I = 0; (I < Firmware.Parts.Length) && (I < 64); I++)
            {
                var Part = Firmware.Parts[I];
                var Offset = (Part.A == PakImage.EmptyOffset) ? "-" : $"0x{Part.Offset:x}";
                yield return new KeyValuePair<string, string>($"mtd{I}",
                    $"{Part.Name} device={Part.Device} offset={Offset} size={Part.Length}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Used = 0;
            foreach (var Section in Firmware.Sections)
                if (Section.Length > 0)
                    Used++;

            return $"Reolink/Swann PAK firmware ({Used} sections, {(Firmware.Is64 ? 64 : 32)}-bit)";
        }

        /// <summary>
        /// Child view as a store window: a memory-backed <c>Image.Window</c> keeps the
        /// parent array as <c>Raw</c> (with a separate Offset), which byte[]-based readers
        /// (kernel/filesystem) would read from the wrong place. A store window always has
        /// Offset 0 and materializes the correct slice on demand.
        /// </summary>
        private static ImageData ChildStore(ImageData Image, long Offset, long Length)
        {
            try
            {
                var Store = Image.ToStore();
                return new ImageData(Store, Offset, Length, "");
            }
            catch
            {
                return Image.Window(Offset, Length, "");
            }
        }

        private static string Sanitize(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return "section";

            var Builder = new System.Text.StringBuilder(Value.Length);
            foreach (var Symbol in Value)
            {
                if ((Symbol >= 'a') && (Symbol <= 'z') || (Symbol >= 'A') && (Symbol <= 'Z') ||
                    (Symbol >= '0') && (Symbol <= '9') || (Symbol == '.') || (Symbol == '_') || (Symbol == '-'))
                    Builder.Append(Symbol);
                else
                    Builder.Append('_');
            }
            return Builder.ToString();
        }
    }
}
