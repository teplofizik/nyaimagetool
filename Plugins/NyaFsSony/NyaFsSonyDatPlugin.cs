using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsSony
{
    /// <summary>
    /// Sony camera firmware update (`.dat` / `FirmwareData_*`). Decrypts the
    /// CXD90014 FDAT payload and exposes `firmware.tar` and `updater.img`.
    /// Read-only; no signing or repacking.
    /// </summary>
    public class NyaFsSonyDatPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Sony camera firmware update (`.dat` / `FirmwareData_*`). Decrypts the CXD90014 FDAT payload and exposes " +
            "`firmware.tar` and `updater.img`. Read-only; no signing or repacking.";

        public NyaFsSonyDatPlugin() : base("image.sony-dat", "sony-dat")
        {
        }

        public override string DisplayName => "Sony camera firmware (DAT/FDAT)";
        public override string[] Aliases => new[] { "sony", "sony-firmware", "fdat" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SonyDatImage CacheImage;

        private SonyDatImage Parse(ImageData Image)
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

                var Parsed = SonyDatImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => SonyDatImage.Probe(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("firmware.tar", ImageKind.Unknown, null,
                    -1, Firmware.FirmwareTar.Length, Firmware.FirmwareTar,
                    CompressionType.IH_COMP_NONE, null,
                    "Sony firmware payload (" + Firmware.FirmwareTar.Length + " bytes)", null,
                    false, true),
                new ContainedImage("updater.img", ImageKind.Unknown, null,
                    -1, Firmware.UpdaterImg.Length, Firmware.UpdaterImg,
                    CompressionType.IH_COMP_NONE, null,
                    "Sony updater (cramfs, " + Firmware.UpdaterImg.Length + " bytes)")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("crypter", Firmware.Crypter);
            yield return new KeyValuePair<string, string>("model", "0x" + Firmware.Model.ToString("x8"));
            yield return new KeyValuePair<string, string>("region", Firmware.Region.ToString());
            yield return new KeyValuePair<string, string>("version", Firmware.Version);
            if (Firmware.IsAccessory)
                yield return new KeyValuePair<string, string>("accessory", "true");
            if (Firmware.IsLens)
                yield return new KeyValuePair<string, string>("lens", "true");
            yield return new KeyValuePair<string, string>("firmware-size", Firmware.FirmwareSize.ToString());
            yield return new KeyValuePair<string, string>("updater-size", Firmware.UpdaterSize.ToString());
            yield return new KeyValuePair<string, string>("fdat-crc", "0x" + Firmware.FdatChecksum.ToString("x8"));
            foreach (var Descriptor in Firmware.NormalUsbDescriptors)
                yield return new KeyValuePair<string, string>("usb-normal",
                    Descriptor.Vid.ToString("x4") + ":" + Descriptor.Pid.ToString("x4"));
            foreach (var Descriptor in Firmware.UpdaterUsbDescriptors)
                yield return new KeyValuePair<string, string>("usb-updater",
                    Descriptor.Vid.ToString("x4") + ":" + Descriptor.Pid.ToString("x4"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "Sony camera firmware " + Firmware.Version +
                " (model 0x" + Firmware.Model.ToString("x8") + ", " + Firmware.Crypter + ")";
        }
    }
}
