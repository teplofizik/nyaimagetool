using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// HiSilicon "HDVS" camera FLS firmware. Read-only; images are exposed by
    /// their stored names and verified with their zlib CRC32.
    /// </summary>
    public sealed class NyaFsHiSiliconFlsPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "HiSilicon \"HDVS\" camera FLS firmware. Read-only; images are exposed by their stored names and verified" +
            "with their zlib CRC32.";

        public NyaFsHiSiliconFlsPlugin() : base("image.hisilicon-fls", "hisilicon-fls")
        {
        }

        public override string DisplayName => "HiSilicon HDVS camera FLS firmware";
        public override string[] Aliases => new[] { "hisilicon-fls", "hdvs", "hdvs-fls", "hisi-fls", "flspack" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private HiSiliconFlsImage CacheImage;

        private HiSiliconFlsImage Parse(ImageData Image)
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

                HiSiliconFlsImage Parsed = null;
                try
                {
                    Parsed = HiSiliconFlsImage.TryParse(Image.ReadArray(0, Image.Length));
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
            foreach (var Entry in Firmware.Images)
            {
                var Name = Entry.Name;
                var Suffix = 2;
                while (!Used.Add(Name))
                {
                    var Dot = Name.LastIndexOf('.');
                    Name = (Dot > 0)
                        ? Name.Substring(0, Dot) + "_" + Suffix + Name.Substring(Dot)
                        : Name + "_" + Suffix;
                    Suffix++;
                }

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, 0,
                    Entry.Data.Length, Entry.Data, CompressionType.IH_COMP_NONE, null,
                    $"HiSilicon HDVS {Entry.AppType} image {Entry.ImageNumber} (crc32 0x{Entry.Crc32:x8})"));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("images", Firmware.Images.Length.ToString());
            yield return new KeyValuePair<string, string>("file-size", Firmware.FileSize.ToString());
            yield return new KeyValuePair<string, string>("block-size", Firmware.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("images-size", Firmware.ImagesSize.ToString());
            foreach (var Entry in Firmware.Images)
                yield return new KeyValuePair<string, string>("image" + Entry.Index,
                    $"{Entry.Name} apptype={Entry.AppType} imageNr={Entry.ImageNumber} size={Entry.ImageSize} crc32=0x{Entry.Crc32:x8}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"HiSilicon HDVS camera FLS firmware ({Firmware.Images.Length} images, {Firmware.FileSize} bytes)";
        }
    }
}
