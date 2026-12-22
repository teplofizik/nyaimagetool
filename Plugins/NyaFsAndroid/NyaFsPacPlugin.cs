using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>
    /// Spreadtrum/Unisoc PAC firmware (Android download-mode package).
    /// Entries are exposed lazily as children; read-only.
    /// </summary>
    public sealed class NyaFsPacPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Spreadtrum/Unisoc PAC firmware (Android download-mode package). Entries are exposed lazily as children; " +
            "read-only.";

        public NyaFsPacPlugin() : base("image.spd-pac", "spd-pac")
        {
        }

        public override string DisplayName => "Spreadtrum/Unisoc PAC";
        public override string[] Aliases => new[] { "spd-pac", "pac", "unisoc-pac", "spreadtrum-pac" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private PacImage CacheImage;

        private PacImage Parse(ImageData Image)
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

                PacImage Parsed = null;
                try
                {
                    Parsed = PacImage.TryParse(Image.ReadArray(0, Image.Length));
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

            foreach (var Entry in Firmware.Files)
            {
                if (!Entry.HasData(Image.Length))
                    continue;

                var Name = !String.IsNullOrEmpty(Entry.Name) ? Entry.Name : Entry.Id;
                Name = Sanitize(Name);
                if (String.IsNullOrEmpty(Name))
                    Name = "image";

                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                var Description = $"PAC {Entry.Id} ({Entry.Name}) size {Entry.Size}";
                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Entry.Offset, Entry.Size, null,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false, Image.Window(Entry.Offset, Entry.Size)));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("packer", Firmware.PackerVersion);
            yield return new KeyValuePair<string, string>("product", Firmware.Product);
            yield return new KeyValuePair<string, string>("firmware", Firmware.FirmwareVersion);
            yield return new KeyValuePair<string, string>("files", Firmware.FileCount.ToString());
            yield return new KeyValuePair<string, string>("declared-size", Firmware.DeclaredSize.ToString());
            if (Firmware.Truncated)
                yield return new KeyValuePair<string, string>("truncated", "yes");

            for (var I = 0; (I < Firmware.Files.Length) && (I < 48); I++)
            {
                var Entry = Firmware.Files[I];
                var Value = $"id={Entry.Id} name={Entry.Name} size={Entry.Size} offset=0x{Entry.Offset:x} flags=0x{Entry.Flags:x}";
                yield return new KeyValuePair<string, string>($"file{I}", Value);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Product = String.IsNullOrEmpty(Firmware.Product) ? "" : " " + Firmware.Product;
            var Version = String.IsNullOrEmpty(Firmware.FirmwareVersion) ? "" : " " + Firmware.FirmwareVersion;
            var Truncated = Firmware.Truncated ? ", truncated" : "";
            return $"Spreadtrum PAC{Product}{Version} ({Firmware.FileCount} files{Truncated})";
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
