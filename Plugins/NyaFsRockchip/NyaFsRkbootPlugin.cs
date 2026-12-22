using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsRockchip
{
    /// <summary>
    /// Rockchip RKBoot / MiniLoaderAll image: entries (471/472/loader) are
    /// exposed as lazy children. Read-only.
    /// </summary>
    public sealed class NyaFsRkbootPlugin : CompositeImagePlugin
    {
        public override string Description => "Rockchip RKBoot / MiniLoaderAll image: entries (471/472/loader) are exposed as lazy children. Read-only.";

        public NyaFsRkbootPlugin() : base("image.rkboot", "rkboot")
        {
        }

        public override string DisplayName => "Rockchip RKBoot loader";
        public override string[] Aliases => new[] { "rkboot", "rk-boot", "miniloader", "miniloaderall" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private RkbootImage CacheImage;

        private RkbootImage Parse(ImageData Image)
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

                RkbootImage Parsed = null;
                try
                {
                    if ((Image.Length >= RkbootImage.HeaderSize + RkbootImage.CrcSize) &&
                        (Image.Length <= RkbootImage.MaxSize))
                    {
                        var Head = Image.ReadArray(0, RkbootImage.HeaderSize);
                        if (RkbootImage.HasSignature(Head))
                            Parsed = RkbootImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var Loader = Parse(Image);
            if (Loader == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>();

            foreach (var Entry in Loader.Entries)
            {
                if ((Entry.DataSize == 0) ||
                    ((long)Entry.DataOffset + Entry.DataSize > Image.Length))
                    continue;

                var Name = String.IsNullOrEmpty(Entry.Name) ? "entry" : Entry.Name;
                Name = Sanitize(Name);
                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                var Group = Entry.Group == RkbootImage.Group.Loader ? "loader"
                    : Entry.Group == RkbootImage.Group.E471 ? "471" : "472";
                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Entry.DataOffset, Entry.DataSize, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"RKBoot {Group} entry type {Entry.Type}",
                    null, false, false, Image.Window(Entry.DataOffset, Entry.DataSize)));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Loader = Parse(Image);
            if (Loader == null)
                yield break;

            yield return new KeyValuePair<string, string>("tag", Loader.Tag == 0x544F4F42 ? "BOOT" : "LDR ");
            yield return new KeyValuePair<string, string>("version", "0x" + Loader.Version.ToString("x"));
            yield return new KeyValuePair<string, string>("merge", "0x" + Loader.MergeVersion.ToString("x"));
            yield return new KeyValuePair<string, string>("chip", Loader.Chip);
            yield return new KeyValuePair<string, string>("release", Loader.ReleaseTime);
            yield return new KeyValuePair<string, string>("entries", Loader.Entries.Length.ToString());
            yield return new KeyValuePair<string, string>("sign", Loader.SignFlag ? "yes" : "no");
            yield return new KeyValuePair<string, string>("rc4", Loader.Rc4Flag ? "yes" : "no");
            yield return new KeyValuePair<string, string>("crc", Loader.CrcValid ? "ok" : "unchecked");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Loader = Parse(Image);
            if (Loader == null)
                return null;

            var Crc = Loader.CrcValid ? ", crc ok" : "";
            return $"Rockchip RKBoot v{Loader.Version} (chip {Loader.Chip}, " +
                $"{Loader.Entries.Length} entries{Crc})";
        }

        private static string Sanitize(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return null;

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
