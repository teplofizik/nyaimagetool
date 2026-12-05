using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsMotorola
{
    /// <summary>
    /// Motorola P2K "Superfile" (.sbf). Read-only: exposes the code groups as
    /// lazy children (`ramdld`, `cg_<address>`). Section data can be extracted
    /// with `extract`.
    /// </summary>
    public sealed class NyaFsSbfPlugin : CompositeImagePlugin
    {
        public NyaFsSbfPlugin() : base("image.sbf", "sbf")
        {
        }

        public override string DisplayName => "Motorola P2K Superfile";
        public override string[] Aliases => new[] { "sbf", "motorola-sbf", "p2k-sbf", "superfile" };
        public override string[] Extensions => new[] { ".sbf" };
        public override int Priority => 100;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SbfImage CacheImage;

        private SbfImage Parse(ImageData Image)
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

                SbfImage Parsed = null;
                try
                {
                    if ((Image.Length >= 0x300) && (Image.Length <= SbfImage.MaxSize))
                        Parsed = SbfImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Sbf = Parse(Image);
            if (Sbf == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var Section in Sbf.Sections)
            {
                var Name = (Section.Index == 0) ? "ramdld" : $"cg_{Section.Address:x8}";
                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Section.DataOffset, Section.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"P2K code group @0x{Section.Address:x8} size={Section.Size}", null,
                    false, false, Image.Window(Section.DataOffset, Section.Size, "")));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Sbf = Parse(Image);
            if (Sbf == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Sbf.Version);
            yield return new KeyValuePair<string, string>("build-date", Sbf.BuildDate);
            yield return new KeyValuePair<string, string>("sections", Sbf.Sections.Length.ToString());

            foreach (var Section in Sbf.Sections)
                yield return new KeyValuePair<string, string>($"section{Section.Index}",
                    $"@0x{Section.Address:x8} offset=0x{Section.DataOffset:x} size={Section.Size}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Sbf = Parse(Image);
            return (Sbf == null) ? null : $"Motorola P2K SBF {Sbf.Version} ({Sbf.Sections.Length} groups)";
        }
    }
}
