using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsEBook
{
    /// <summary>
    /// Onyx Boox `update.upx` firmware reader. The .upx is an AES-128-CFB
    /// encrypted ZIP; the model is identified by trying the public key table
    /// against the first ZIP local header. Read-only; ZIP entries are exposed
    /// as lazy children (outer CFB decryption + deflate on demand).
    /// </summary>
    public sealed class NyaFsBooxPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Onyx Boox `update.upx` firmware reader. The .upx is an AES-128-CFB encrypted ZIP; the model is identified " +
            "by trying the public key table against the first ZIP local header. Read-only; ZIP entries are exposed as " +
            "lazy children (outer CFB decryption + deflate on demand).";

        public NyaFsBooxPlugin() : base("image.boox", "boox")
        {
        }

        public override string DisplayName => "Onyx Boox update.upx firmware";
        public override string[] Aliases => new[]
        {
            "boox", "onyx", "onyx-boox", "boox-update", "boox-upx", "update-upx"
        };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override string[] Extensions => new[] { ".upx" };
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BooxUpdateImage CacheImage;

        private BooxUpdateImage Parse(ImageData Image)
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

                BooxUpdateImage Parsed = null;
                try
                {
                    Parsed = BooxUpdateImage.TryParse(Image);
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
            foreach (var Entry in Firmware.Entries)
            {
                var Name = Entry.Name;
                var Suffix = 2;
                while (!Used.Add(Name))
                {
                    var Dot = Name.LastIndexOf('.');
                    var Slash = Name.LastIndexOf('/');
                    Name = (Dot > Slash)
                        ? Name.Substring(0, Dot) + "_" + Suffix + Name.Substring(Dot)
                        : Name + "_" + Suffix;
                    Suffix++;
                }

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                    Entry.Size, null, CompressionType.IH_COMP_NONE, null,
                    $"Onyx Boox update.upx ZIP entry {Entry.Name} (model {Firmware.Model})",
                    null, false, false, Firmware.OpenEntry(Entry)));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("layout", "onyx-boox-upx");
            yield return new KeyValuePair<string, string>("device", Firmware.DeviceName);
            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("cipher", "aes-128-cfb128");
            yield return new KeyValuePair<string, string>("entries", Firmware.Entries.Length.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Onyx Boox update.upx (model {Firmware.Model}, AES-128-CFB, {Firmware.Entries.Length} ZIP entries)";
        }
    }
}
