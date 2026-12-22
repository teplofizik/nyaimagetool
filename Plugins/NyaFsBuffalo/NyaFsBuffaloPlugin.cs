using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsBuffalo
{
    /// <summary>
    /// Buffalo router firmware (tagged and/or encrypted "start"/"asar1"
    /// container, public "Buffalo" key). Read-only.
    /// </summary>
    public sealed class NyaFsBuffaloPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Buffalo router firmware (tagged and/or encrypted \"start\"/\"asar1\" container, public \"Buffalo\" key)." +
            "Read-only.";

        public NyaFsBuffaloPlugin() : base("image.buffalo", "buffalo")
        {
        }

        public override string DisplayName => "Buffalo router firmware";
        public override string[] Aliases => new[] { "buffalo", "buffalo-tag", "buffalo-enc" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 108;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BuffaloFirmwareImage CacheImage;

        private BuffaloFirmwareImage Parse(ImageData Image)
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

                BuffaloFirmwareImage Parsed = null;
                try
                {
                    if ((Image.Length >= 64) && (Image.Length <= BuffaloFirmwareImage.MaxImageSize))
                        Parsed = BuffaloFirmwareImage.TryParse(Image);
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
                    (Part.Offset + Part.Size > Firmware.Decrypted.Length))
                    continue;

                var Content = new byte[Part.Size];
                Buffer.BlockCopy(Firmware.Decrypted, (int)Part.Offset, Content, 0, (int)Part.Size);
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

            yield return new KeyValuePair<string, string>("container",
                Firmware.Kind == BuffaloFirmwareImage.ContainerKind.Tagged ? "tagged" : "encrypted");
            if (!String.IsNullOrEmpty(Firmware.Product))
                yield return new KeyValuePair<string, string>("product", Firmware.Product);
            if (!String.IsNullOrEmpty(Firmware.Brand))
                yield return new KeyValuePair<string, string>("brand", Firmware.Brand);
            if (!String.IsNullOrEmpty(Firmware.Version))
                yield return new KeyValuePair<string, string>("version", Firmware.Version);
            if (!String.IsNullOrEmpty(Firmware.Region))
                yield return new KeyValuePair<string, string>("region", Firmware.Region);
            if (!String.IsNullOrEmpty(Firmware.Platform))
                yield return new KeyValuePair<string, string>("platform", Firmware.Platform);
            if (!String.IsNullOrEmpty(Firmware.Language))
                yield return new KeyValuePair<string, string>("language", Firmware.Language);
            if (!String.IsNullOrEmpty(Firmware.HardwareVersion))
                yield return new KeyValuePair<string, string>("hw-version", Firmware.HardwareVersion);
            yield return new KeyValuePair<string, string>("seed", "0x" + Firmware.Seed.ToString("x2"));
            yield return new KeyValuePair<string, string>("checksum", Firmware.ChecksumValid ? "ok" : "mismatch");
            yield return new KeyValuePair<string, string>("payload", Firmware.Decrypted.Length.ToString());

            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    $"@0x{Part.Offset:x} {Part.Size} bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Product = String.IsNullOrEmpty(Firmware.Product) ? "firmware" : Firmware.Product;
            var Version = String.IsNullOrEmpty(Firmware.Version) ? "" : " v" + Firmware.Version;
            return $"Buffalo {Product}{Version} ({Firmware.Kind.ToString().ToLowerInvariant()}, " +
                $"{Firmware.Partitions.Length} parts, checksum " +
                (Firmware.ChecksumValid ? "ok" : "mismatch") + ")";
        }
    }
}
