using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsSercomm
{
    /// <summary>
    /// Netgear/Sercomm factory image (512-byte sErCoMm header + ZIP + inner
    /// raw flash with uImage/SquashFS). Read-only.
    /// </summary>
    public sealed class NyaFsSercommNetgearPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Netgear/Sercomm factory image (512-byte sErCoMm header + ZIP + inner raw flash with uImage/SquashFS). " +
            "Read-only.";

        public NyaFsSercommNetgearPlugin() : base("image.sercomm-netgear", "sercomm-netgear")
        {
        }

        public override string DisplayName => "Netgear/Sercomm ZIP firmware";
        public override string[] Aliases => new[] { "sercomm-netgear", "netgear-sercomm", "netgear-zip" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 112;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SercommNetgearImage CacheImage;

        private SercommNetgearImage Parse(ImageData Image)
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

                SercommNetgearImage Parsed = null;
                try
                {
                    if ((Image.Length >= SercommNetgearImage.HeaderSize + 4) &&
                        (Image.Length <= SercommNetgearImage.MaxImageSize))
                        Parsed = SercommNetgearImage.TryParse(Image);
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
            foreach (var Part in Firmware.Partitions)
            {
                if ((Part.Offset < 0) || (Part.Size <= 0) ||
                    (Part.Offset + Part.Size > Firmware.Firmware.Length))
                    continue;

                var Content = new byte[Part.Size];
                Buffer.BlockCopy(Firmware.Firmware, Part.Offset, Content, 0, Part.Size);
                Result.Add(new ContainedImage(Part.Name, Part.Kind, null,
                    0, Part.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Part.Description, null,
                    false, false, null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("hw-id", Firmware.HardwareId);
            yield return new KeyValuePair<string, string>("hw-ver", Firmware.HardwareVersion);
            yield return new KeyValuePair<string, string>("sw-ver", Firmware.SoftwareVersion.ToString());
            if (!String.IsNullOrEmpty(Firmware.ArchiveName))
                yield return new KeyValuePair<string, string>("archive", Firmware.ArchiveName);
            yield return new KeyValuePair<string, string>("footer", Firmware.HasFooter ? "present" : "absent");
            yield return new KeyValuePair<string, string>("firmware", Firmware.Firmware.Length.ToString());
            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    $"@0x{Part.Offset:x} {Part.Size} bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Sercomm/Netgear {Firmware.HardwareId} {Firmware.HardwareVersion} " +
                $"sw {Firmware.SoftwareVersion} ({Firmware.Partitions.Length} parts)";
        }
    }
}
