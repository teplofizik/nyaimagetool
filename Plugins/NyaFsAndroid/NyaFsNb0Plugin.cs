using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>
    /// Nokia / FIH `.nb0` firmware: header + 64-byte entry table, partitions are
    /// exposed as lazy children. Read-only.
    /// </summary>
    public sealed class NyaFsNb0Plugin : CompositeImagePlugin
    {
        public NyaFsNb0Plugin() : base("image.nb0", "nb0")
        {
        }

        public override string DisplayName => "Nokia NB0 firmware";
        public override string[] Aliases => new[] { "nb0", "nokia-nb0", "fih-nb0" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override string[] Extensions => new[] { ".nb0" };
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private Nb0Image CacheImage;

        private Nb0Image Parse(ImageData Image)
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

                Nb0Image Parsed = null;
                try
                {
                    if ((Image.Length >= Nb0Image.EntrySize + 4) && (Image.Length <= Nb0Image.MaxSize))
                    {
                        // Header-only prefix is enough: offsets/sizes plus the
                        // "last entry ends at EOF" check against Image.Length.
                        var PrefixLength = Math.Min(Image.Length, 4L + Nb0Image.MaxEntries * Nb0Image.EntrySize);
                        Parsed = Nb0Image.TryParse(Image.ReadArray(0, PrefixLength), Image.Length);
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
            var Name = Image?.SourceName;
            if (!String.IsNullOrEmpty(Name) &&
                !Name.EndsWith(".nb0", StringComparison.OrdinalIgnoreCase))
                return false;

            return Parse(Image) != null;
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>();

            foreach (var Entry in Firmware.Entries)
            {
                if (Entry.Size <= 0)
                    continue;

                var Name = Sanitize(Entry.Name);
                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Entry.Offset, Entry.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"NB0 partition {Entry.Name}", null,
                    false, false, ChildStore(Image, Entry.Offset, Entry.Size)));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("entries", Firmware.Count.ToString());
            for (var I = 0; (I < Firmware.Entries.Length) && (I < 64); I++)
            {
                var Entry = Firmware.Entries[I];
                yield return new KeyValuePair<string, string>($"entry{I}",
                    $"{Entry.Name} offset=0x{Entry.Offset:x} size={Entry.Size}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Nokia NB0 firmware ({Firmware.Entries.Length} partitions)";
        }

        /// <summary>
        /// Child view as a store window: memory-backed <c>Image.Window</c> keeps the parent
        /// array as <c>Raw</c>, and byte[]-based readers would read from its start instead of
        /// the partition offset. A store window has Offset 0 and materializes the right slice.
        /// </summary>
        private static ImageData ChildStore(ImageData Image, long Offset, long Length)
        {
            try
            {
                return new ImageData(Image.ToStore(), Offset, Length, "");
            }
            catch
            {
                return Image.Window(Offset, Length, "");
            }
        }

        private static string Sanitize(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return "partition";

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
