using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsTpLinkFw
{
    /// <summary>
    /// TP-Link v1/v2/v3 firmware header (stock Archer/TL-WR and OpenWrt factory images).
    /// Read-only: the vendor MD5/signature is not regenerated.
    /// </summary>
    public class NyaFsTpLinkFwPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "TP-Link v1/v2/v3 firmware header (stock Archer/TL-WR and OpenWrt factory images). Read-only: the vendor " +
            "MD5/signature is not regenerated.";

        public NyaFsTpLinkFwPlugin() : base("image.tplink-fw", "tplink-fw")
        {
        }

        public override string DisplayName => "TP-Link v1/v2/v3 firmware";
        public override string[] Aliases => new[] { "tp-link-fw", "tplink-stock", "tplink-firmware" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 108;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private TpLinkFirmwareImage CacheImage;

        private TpLinkFirmwareImage Parse(ImageData Image)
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

                var Parsed = TpLinkFirmwareImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => TpLinkFirmwareImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Part in Firmware.Partitions)
            {
                if (Part.Size <= 0)
                    continue;

                byte[] Content = null;
                ImageData Window = null;
                if (Part.Size <= 64L * 1024 * 1024)
                    Content = Image.ReadArray(Part.Offset, Part.Size);
                else
                    Window = Image.Window(Part.Offset, Part.Size, Part.Name);

                Result.Add(new ContainedImage(Part.Name, Part.Kind, null,
                    Part.Offset, Part.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Part.Type, null,
                    false, false,
                    (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("header-version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("fw-version", Firmware.FirmwareVersion);
            if (Firmware.Vendor != null)
                yield return new KeyValuePair<string, string>("vendor", Firmware.Vendor);
            yield return new KeyValuePair<string, string>("hw-id", "0x" + Firmware.HwId.ToString("x8"));
            yield return new KeyValuePair<string, string>("hw-rev", "0x" + Firmware.HwRev.ToString("x8"));
            yield return new KeyValuePair<string, string>("fw-length", Firmware.FwLength.ToString());
            yield return new KeyValuePair<string, string>("md5", Convert.ToHexString(Firmware.Md5).ToLowerInvariant());

            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    Part.Type + " @0x" + Part.Offset.ToString("x") + " " + Part.Size + " bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Types = new List<string>();
            foreach (var Part in Firmware.Partitions)
                Types.Add(Part.Type);

            return "TP-Link v" + Firmware.Version + " firmware (" + String.Join(", ", Types) + ")";
        }
    }
}
