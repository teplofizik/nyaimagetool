using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsMotorola
{
    /// <summary>
    /// Motorola SBF container. Read-only. Supports both formats:
    /// - P2K "Superfile" (E398 etc.): exposes code groups as `ramdld`/`cg_<addr>`.
    /// - Multi-Interface CSF (Droid A855, RIZR Z8): exposes the raw `payload` and
    ///   the P2K code groups matched by the 0x20-byte table as `cgN_<addr>`.
    /// </summary>
    public sealed class NyaFsSbfPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Motorola SBF container. Read-only. Supports both formats: - P2K \"Superfile\" (E398 etc.): exposes code" +
            "groups as `ramdld`/`cg_ `. - Multi-Interface CSF (Droid A855, RIZR Z8): exposes the raw `payload` and the" +
            "P2K code groups matched by the 0x20-byte table as `cgN_ `.";

        public NyaFsSbfPlugin() : base("image.sbf", "sbf")
        {
        }

        public override string DisplayName => "Motorola SBF (P2K / Multi-Interface)";
        public override string[] Aliases => new[]
        {
            "sbf", "motorola-sbf", "p2k-sbf", "superfile",
            "multi-interface", "multi-sbf", "mi-sbf", "csf"
        };
        public override string[] Extensions => new[] { ".sbf" };
        public override int Priority => 100;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private bool CacheValid;
        private SbfImage CacheSbf;
        private MiSbfImage CacheMi;

        private void EnsureParsed(ImageData Image)
        {
            if (Image == null)
                return;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same && CacheValid)
                    return;

                SbfImage Sbf = null;
                MiSbfImage Mi = null;
                try
                {
                    if ((Image.Length >= 0x300) && (Image.Length <= MiSbfImage.MaxSize))
                    {
                        var Data = Image.ReadArray(0, Image.Length);
                        Sbf = SbfImage.TryParse(Data);
                        if (Sbf == null)
                            Mi = MiSbfImage.TryParse(Data);
                    }
                }
                catch
                {
                    Sbf = null;
                    Mi = null;
                }

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheValid = true;
                CacheSbf = Sbf;
                CacheMi = Mi;
            }
        }

        public override bool DetectImage(ImageData Image)
        {
            EnsureParsed(Image);
            return (CacheSbf != null) || (CacheMi != null);
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            EnsureParsed(Image);

            if (CacheSbf != null)
                return BuildP2k(Image, CacheSbf);

            if (CacheMi != null)
                return BuildMulti(Image, CacheMi);

            return Array.Empty<ContainedImage>();
        }

        private static ContainedImage[] BuildP2k(ImageData Image, SbfImage Sbf)
        {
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

        private static ContainedImage[] BuildMulti(ImageData Image, MiSbfImage Mi)
        {
            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var PayloadSize = Image.Length - Mi.DataStart;
            if (PayloadSize > 0)
            {
                Result.Add(new ContainedImage("payload", ImageKind.Unknown, null,
                    Mi.DataStart, PayloadSize, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"Multi-Interface payload @0x{Mi.DataStart:x} size={PayloadSize}", null,
                    false, false, Image.Window(Mi.DataStart, PayloadSize, "")));
            }

            foreach (var Group in Mi.Groups)
            {
                var Name = $"cg{Group.RecordIndex}_{Group.Address:x8}";
                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                var Record = Mi.Records[Group.RecordIndex];
                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Group.DataOffset, Group.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"record {Group.RecordIndex}: 0x{Record.StartAddress:x8}-0x{Record.EndAddress:x8}, " +
                    $"code group @0x{Group.Address:x8} size={Group.Size}", null,
                    false, false, Image.Window(Group.DataOffset, Group.Size, "")));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            EnsureParsed(Image);

            if (CacheSbf != null)
            {
                var Sbf = CacheSbf;
                yield return new KeyValuePair<string, string>("type", "P2K Superfile");
                yield return new KeyValuePair<string, string>("version", Sbf.Version);
                yield return new KeyValuePair<string, string>("build-date", Sbf.BuildDate);
                yield return new KeyValuePair<string, string>("sections", Sbf.Sections.Length.ToString());

                foreach (var Section in Sbf.Sections)
                    yield return new KeyValuePair<string, string>($"section{Section.Index}",
                        $"@0x{Section.Address:x8} offset=0x{Section.DataOffset:x} size={Section.Size}");
                yield break;
            }

            if (CacheMi != null)
            {
                var Mi = CacheMi;
                yield return new KeyValuePair<string, string>("type", "Multi-Interface CSF");
                yield return new KeyValuePair<string, string>("version", Mi.Version);
                yield return new KeyValuePair<string, string>("build-date", Mi.BuildDate);
                yield return new KeyValuePair<string, string>("records", Mi.Count.ToString());
                yield return new KeyValuePair<string, string>("groups", Mi.Groups.Length.ToString());
                yield return new KeyValuePair<string, string>("unmatched", Mi.UnmatchedRecords.ToString());
                yield return new KeyValuePair<string, string>("payload",
                    $"offset=0x{Mi.DataStart:x} size={Image.Length - Mi.DataStart}");

                foreach (var Record in Mi.Records)
                    yield return new KeyValuePair<string, string>($"record{Record.Index}",
                        $"0x{Record.StartAddress:x8}-0x{Record.EndAddress:x8} " +
                        $"kind=0x{Record.Kind:x4}/0x{Record.SubKind:x4} " +
                        $"group={(Record.Matched ? "yes" : "no")}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            EnsureParsed(Image);

            if (CacheSbf != null)
                return $"Motorola P2K SBF {CacheSbf.Version} ({CacheSbf.Sections.Length} groups)";

            if (CacheMi != null)
                return $"Motorola Multi-Interface SBF {CacheMi.Version} " +
                    $"({CacheMi.Count} records, {CacheMi.Groups.Length} groups)";

            return null;
        }
    }
}
