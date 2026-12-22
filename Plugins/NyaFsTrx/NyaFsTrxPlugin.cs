using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;

namespace NyaFsTrx
{
    /// <summary>
    /// Broadcom TRX (`HDR0`) router firmware reader.
    /// Read-only: vendor images may be signed and ASUS/Netgear add vendor footers.
    /// </summary>
    public class NyaFsTrxPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Broadcom TRX (`HDR0`) router firmware reader. Read-only: vendor images may be signed and ASUS/Netgear add " +
            "vendor footers.";

        public NyaFsTrxPlugin() : base("image.trx", "trx")
        {
        }

        public override string DisplayName => "Broadcom TRX router firmware";
        public override string[] Aliases => new[] { "broadcom", "hdr0" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private long CacheOffset;
        private long CacheLength;
        private TrxFirmware CacheFirmware;

        private TrxFirmware Parse(ImageData Image)
        {
            if ((Image == null) || (Image.Raw == null))
                return null;

            lock (CacheLock)
            {
                if (ReferenceEquals(CacheRaw, Image.Raw) &&
                    (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    return CacheFirmware;

                var Parsed = TrxFirmware.TryParse(Image.ReadArray(0, Image.Length));

                CacheRaw = Image.Raw;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheFirmware = Parsed;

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
            foreach (var Part in Firmware.Parts)
            {
                if ((Part.Offset < 0) || (Part.Size <= 0) ||
                    ((long)Part.Offset + Part.Size > Firmware.Raw.Length))
                    continue;

                var Data = new byte[Part.Size];
                Buffer.BlockCopy(Firmware.Raw, Part.Offset, Data, 0, Part.Size);
                Result.Add(new ContainedImage(Part.Name, ImageKind.Unknown, null, Part.Offset, Part.Size, Data));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("length", $"0x{Firmware.Length:x}");
            yield return new KeyValuePair<string, string>("crc32", $"0x{Firmware.Crc32:x8}");
            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("parts", Firmware.Parts.Length.ToString());
            if (!String.IsNullOrEmpty(Firmware.AsusProduct))
                yield return new KeyValuePair<string, string>("asus-product", Firmware.AsusProduct);
            if (!String.IsNullOrEmpty(Firmware.AsusVersion))
                yield return new KeyValuePair<string, string>("asus-version", Firmware.AsusVersion);

            foreach (var Part in Firmware.Parts)
                yield return new KeyValuePair<string, string>(Part.Name,
                    $"0x{Part.Offset:x}+0x{Part.Size:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var RootFs = Firmware.RootFs;
            if (RootFs != null)
                return $"Broadcom TRX, {Firmware.Parts.Length} parts, rootfs @0x{RootFs.Offset:x}";

            return $"Broadcom TRX, {Firmware.Parts.Length} parts";
        }
    }
}
