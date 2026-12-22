using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsEBook
{
    /// <summary>
    /// Kobo / Tolino firmware update ZIP reader. Read-only; every archive entry
    /// is exposed as a child and inspected by the standard pipeline
    /// (KoboRoot.tgz is a gzip tar, upgrade/*/uImage is a uImage, etc.).
    /// </summary>
    public sealed class NyaFsKoboPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Kobo / Tolino firmware update ZIP reader. Read-only; every archive entry is exposed as a child and " +
            "inspected by the standard pipeline (KoboRoot.tgz is a gzip tar, upgrade/*/uImage is a uImage, etc.).";

        public NyaFsKoboPlugin() : base("image.kobo", "kobo")
        {
        }

        public override string DisplayName => "Kobo/Tolino e-reader firmware update";
        public override string[] Aliases => new[] { "kobo", "kobo-update", "tolino", "tolino-update" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private KoboUpdateImage CacheImage;

        private KoboUpdateImage Parse(ImageData Image)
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

                KoboUpdateImage Parsed = null;
                try
                {
                    byte[] Data = (Raw != null && Image.Offset == 0 && Image.Length == Raw.Length)
                        ? Raw
                        : Image.Materialize();
                    Parsed = KoboUpdateImage.TryParse(Data);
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
            foreach (var Entry in Firmware.Entries)
            {
                var Content = KoboUpdateImage.ExtractEntry(Firmware.Raw, Entry.Name);
                if (Content == null)
                    continue;
                Result.Add(new ContainedImage(Entry.Name, ImageKind.Unknown, null, 0,
                    Content.Length, Content, CompressionType.IH_COMP_NONE, null,
                    $"Kobo/Tolino update ZIP entry {Entry.Name}"));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("layout", "kobo-update-zip");
            yield return new KeyValuePair<string, string>("entries", Firmware.Entries.Length.ToString());
            if (Firmware.HasRoot)
                yield return new KeyValuePair<string, string>("kobo-root", "KoboRoot.tgz");
            for (var I = 0; I < Firmware.Entries.Length; I++)
            {
                var Entry = Firmware.Entries[I];
                yield return new KeyValuePair<string, string>("file" + I,
                    $"name={Entry.Name} size={Entry.Size} compressed={Entry.CompressedSize}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Kobo/Tolino update ZIP ({Firmware.Entries.Length} entries" +
                (Firmware.HasRoot ? ", KoboRoot.tgz" : "") + ")";
        }
    }
}
