using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// Smtsec HiSilicon camera FLS firmware (e.g. SIP-E200STA). Read-only;
    /// entries are exposed by their stored file paths.
    /// </summary>
    public sealed class NyaFsSmtsecFlsPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Smtsec HiSilicon camera FLS firmware (e.g. SIP-E200STA). Read-only; entries are exposed by their stored " +
            "file paths.";

        public NyaFsSmtsecFlsPlugin() : base("image.smtsec-fls", "smtsec-fls")
        {
        }

        public override string DisplayName => "Smtsec HiSilicon camera FLS firmware";
        public override string[] Aliases => new[] { "smtsec-fls", "smtsec", "fls", "sip-e200sta", "smtpack" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SmtsecFlsImage CacheImage;

        private SmtsecFlsImage Parse(ImageData Image)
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

                SmtsecFlsImage Parsed = null;
                try
                {
                    Parsed = SmtsecFlsImage.TryParse(Image.ReadArray(0, Image.Length));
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
            foreach (var File in Firmware.Files)
            {
                var Name = File.Name;
                var Suffix = 2;
                while (!Used.Add(Name))
                {
                    var Dot = Name.LastIndexOf('.');
                    Name = (Dot > 0)
                        ? Name.Substring(0, Dot) + "_" + Suffix + Name.Substring(Dot)
                        : Name + "_" + Suffix;
                    Suffix++;
                }

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, File.Offset,
                    File.Size, File.Data, CompressionType.IH_COMP_NONE, null,
                    $"Smtsec FLS entry {File.Index} ({File.Name}, offset 0x{File.Offset:x})"));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("images", Firmware.NumImages.ToString());
            yield return new KeyValuePair<string, string>("file-size", Firmware.FileSize.ToString());
            yield return new KeyValuePair<string, string>("block-size", Firmware.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("header-flags",
                $"0x{Firmware.Unknown1:x}, 0x{Firmware.Unknown2:x}, 0x{Firmware.Unknown3:x}");
            foreach (var File in Firmware.Files)
                yield return new KeyValuePair<string, string>("file" + File.Index,
                    $"{File.Name} size={File.Size} offset=0x{File.Offset:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Smtsec HiSilicon camera FLS firmware ({Firmware.NumImages} files, {Firmware.FileSize} bytes)";
        }
    }
}
