using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsMcuImage
{
    /// <summary>
    /// DFU firmware reader: standard DFU 1.1 suffix and/or 16-byte LPC43xx
    /// DFU prefix. Exposes the stripped payload as a lazy child
    /// `firmware.bin` so nested formats (FIT, Zynq boot image, U-Boot env,
    /// raw ARM firmware) are detected normally.
    /// </summary>
    public sealed class NyaFsDfuPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "DFU firmware reader: standard DFU 1.1 suffix and/or 16-byte LPC43xx DFU prefix. Exposes the stripped " +
            "payload as a lazy child `firmware.bin` so nested formats (FIT, Zynq boot image, U-Boot env, raw ARM " +
            "firmware) are detected normally.";

        public NyaFsDfuPlugin() : base("image.dfu", "dfu")
        {
        }

        public override string DisplayName => "DFU firmware container";
        public override string[] Aliases => new[] { "dfu-suffix", "lpc-dfu", "lpcdfu" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;

        // Strip the DFU wrapper before FIT/Zynq/raw payload detection.
        public override int Priority => 115;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DfuImage CacheImage;

        private DfuImage Parse(ImageData Image)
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

                DfuImage Parsed = null;
                try
                {
                    Parsed = DfuImage.TryParse(Image);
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

            return new[]
            {
                new ContainedImage(
                    "firmware.bin",
                    ImageKind.Unknown,
                    null,
                    Firmware.PayloadOffset,
                    Firmware.PayloadSize,
                    null,
                    CompressionType.IH_COMP_NONE,
                    null,
                    $"DFU payload ({Firmware.PayloadSize} bytes @0x{Firmware.PayloadOffset:x})",
                    null,
                    false,
                    false,
                    Image.Window(Firmware.PayloadOffset, Firmware.PayloadSize, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("layout", Firmware.Layout);
            yield return new KeyValuePair<string, string>("payload-offset", $"0x{Firmware.PayloadOffset:x}");
            yield return new KeyValuePair<string, string>("payload-size", Firmware.PayloadSize.ToString());

            if (Firmware.HasSuffix && Firmware.SuffixInfo != null)
            {
                var S = Firmware.SuffixInfo;
                yield return new KeyValuePair<string, string>("vid", $"0x{S.IdVendor:x4}");
                yield return new KeyValuePair<string, string>("pid", $"0x{S.IdProduct:x4}");
                yield return new KeyValuePair<string, string>("bcd-device", $"0x{S.BcdDevice:x4}");
                yield return new KeyValuePair<string, string>("bcd-dfu", $"0x{S.BcdDfu:x4}");
                yield return new KeyValuePair<string, string>("crc", $"0x{S.StoredCrc:x8}");
            }

            if (Firmware.HasLpcPrefix)
            {
                yield return new KeyValuePair<string, string>("lpc-prefix", Firmware.LpcPrefixVariant);
                yield return new KeyValuePair<string, string>("lpc-blocks", Firmware.LpcBlocks.ToString());
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            if (Firmware.HasSuffix && Firmware.SuffixInfo != null)
            {
                var S = Firmware.SuffixInfo;
                string Prefix = Firmware.HasLpcPrefix
                    ? $"LPC prefix {Firmware.LpcBlocks} blocks + "
                    : "";
                return $"DFU firmware ({Prefix}DFU suffix VID 0x{S.IdVendor:x4} PID 0x{S.IdProduct:x4}, " +
                       $"payload {Firmware.PayloadSize} bytes)";
            }

            return $"LPC DFU firmware ({Firmware.LpcPrefixVariant} prefix, {Firmware.LpcBlocks} blocks, " +
                   $"payload {Firmware.PayloadSize} bytes)";
        }
    }
}
