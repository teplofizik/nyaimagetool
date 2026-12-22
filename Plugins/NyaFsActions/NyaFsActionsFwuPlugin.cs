using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;

namespace NyaFsActions
{
    /// <summary>
    /// Actions FWU firmware update container (`fwimage.upg`, e.g. Micca N7 /
    /// N8 / N10 / M123A-M photo frames). The update body is vendor-encrypted;
    /// this plugin validates the header and reports its metadata.
    /// </summary>
    public sealed class NyaFsActionsFwuPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Actions FWU firmware update container (`fwimage.upg`, e.g. Micca N7 / N8 / N10 / M123A-M photo frames). " +
            "The update body is vendor-encrypted; this plugin validates the header and reports its metadata.";

        public NyaFsActionsFwuPlugin() : base("image.actions-fwu", "actions-fwu")
        {
        }

        public override string DisplayName => "Actions FWU firmware update";
        public override string[] Aliases => new[] { "actions-fwu", "actions-upg", "fwu", "upg" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 110;

        public override bool SupportWrite => false;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private ActionsFwuImage CacheImage;

        private ActionsFwuImage Parse(ImageData Image)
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

                ActionsFwuImage Parsed = null;
                try
                {
                    Parsed = ActionsFwuImage.TryParse(Image);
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

        public override ContainedImage[] GetImages(ImageData Image) =>
            Array.Empty<ContainedImage>();

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("format", "actions-fwu");
            yield return new KeyValuePair<string, string>("version", $"0x{Firmware.Version:x2}");
            yield return new KeyValuePair<string, string>("variant", $"0x{Firmware.Variant:x2}");
            yield return new KeyValuePair<string, string>("crypto", Firmware.CryptoVariant);
            yield return new KeyValuePair<string, string>("fw-size", $"0x{Firmware.FirmwareSize:x}");
            yield return new KeyValuePair<string, string>("block-size", Firmware.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("blocks", Firmware.Blocks.ToString());
            yield return new KeyValuePair<string, string>("payload-offset", $"0x{Firmware.PayloadOffset:x}");
            if (Firmware.TrailingBytes > 0)
                yield return new KeyValuePair<string, string>("trailing", Firmware.TrailingBytes.ToString());
            yield return new KeyValuePair<string, string>("signature2", Convert.ToHexString(Firmware.Signature2).ToLowerInvariant());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Actions FWU firmware update (version 0x{Firmware.Version:x2}, {Firmware.CryptoVariant}, " +
                   $"{Firmware.Blocks} × {Firmware.BlockSize} bytes, encrypted payload)";
        }
    }
}
