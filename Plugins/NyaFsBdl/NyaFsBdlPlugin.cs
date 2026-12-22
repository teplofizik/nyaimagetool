using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsBdl
{
    /// <summary>
    /// BDL firmware package (`ibdl` container, `ipkg` packages): package files
    /// are exposed as lazy children. Read-only.
    /// </summary>
    public sealed class NyaFsBdlPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "BDL firmware package (`ibdl` container, `ipkg` packages): package files are exposed as lazy children. " +
            "Read-only.";

        public NyaFsBdlPlugin() : base("image.bdl", "bdl")
        {
        }

        public override string DisplayName => "BDL firmware package";
        public override string[] Aliases => new[] { "bdl", "ibdl", "ipkg" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BdlImage CacheImage;

        private BdlImage Parse(ImageData Image)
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

                BdlImage Parsed = null;
                try
                {
                    if ((Image.Length >= BdlImage.HeaderSize + BdlImage.ListEntrySize) &&
                        (Image.Length <= BdlImage.MaxSize))
                    {
                        var Head = Image.ReadArray(0, 4);
                        if (BdlImage.HasSignature(Head))
                            Parsed = BdlImage.TryParse(Image.ReadArray(0, Image.Length));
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

        public override bool DetectImage(ImageData Image) => Parse(Image) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>();
            var Multiple = Firmware.Packages.Length > 1;

            foreach (var Package in Firmware.Packages)
            {
                foreach (var File in Package.Files)
                {
                    if (File.Size <= 0)
                        continue;

                    var Name = String.IsNullOrEmpty(File.Name) ? "file" : File.Name;
                    Name = Sanitize(Name);
                    if (Multiple && !String.IsNullOrEmpty(Package.Name))
                        Name = Sanitize(Package.Name) + "/" + Name;

                    var Unique = Name;
                    var Suffix = 2;
                    while (!Used.Add(Unique))
                        Unique = Name + "_" + (Suffix++);

                    Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                        File.Offset, File.Size, null,
                        CompressionType.IH_COMP_NONE, null,
                        $"BDL {Package.Name} entry, crc 0x{File.Crc:x8}",
                        null, false, false, Image.Window(File.Offset, File.Size)));
                }
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            if (!String.IsNullOrEmpty(Firmware.FileVersion))
                yield return new KeyValuePair<string, string>("file-version", Firmware.FileVersion);
            if (!String.IsNullOrEmpty(Firmware.Date))
                yield return new KeyValuePair<string, string>("date", Firmware.Date);
            if (!String.IsNullOrEmpty(Firmware.Manufacturer))
                yield return new KeyValuePair<string, string>("manufacturer", Firmware.Manufacturer);
            if (!String.IsNullOrEmpty(Firmware.Model))
                yield return new KeyValuePair<string, string>("model", Firmware.Model);
            if (!String.IsNullOrEmpty(Firmware.Version))
                yield return new KeyValuePair<string, string>("version", Firmware.Version);
            yield return new KeyValuePair<string, string>("packages", Firmware.Packages.Length.ToString());

            for (var I = 0; (I < Firmware.Packages.Length) && (I < 16); I++)
            {
                var Package = Firmware.Packages[I];
                yield return new KeyValuePair<string, string>($"package{I}",
                    $"name={Package.Name} version={Package.Version} files={Package.Files.Length} " +
                    $"offset=0x{Package.Offset:x} size={Package.Size}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Model = String.IsNullOrEmpty(Firmware.Model) ? "" : " " + Firmware.Model;
            var Version = String.IsNullOrEmpty(Firmware.Version) ? "" : " v" + Firmware.Version;
            var Files = 0;
            foreach (var Package in Firmware.Packages)
                Files += Package.Files.Length;

            return $"BDL package{Model}{Version} ({Firmware.Packages.Length} packages, {Files} files)";
        }

        private static string Sanitize(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return null;

            var Builder = new System.Text.StringBuilder(Value.Length);
            foreach (var Symbol in Value)
            {
                if ((Symbol >= 'a') && (Symbol <= 'z') || (Symbol >= 'A') && (Symbol <= 'Z') ||
                    (Symbol >= '0') && (Symbol <= '9') || (Symbol == '.') || (Symbol == '_') ||
                    (Symbol == '-') || (Symbol == '/'))
                    Builder.Append(Symbol);
                else
                    Builder.Append('_');
            }
            return Builder.ToString();
        }
    }
}
