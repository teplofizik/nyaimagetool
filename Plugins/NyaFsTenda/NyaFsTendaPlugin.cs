using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsTenda
{
    /// <summary>
    /// Tenda router firmware: uImage+TRX (AC15), Realtek cr6c/cs6c (AC10)
    /// and Tenda trx2 uImage wrappers. Read-only.
    /// </summary>
    public sealed class NyaFsTendaPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Tenda router firmware: uImage+TRX (AC15), Realtek cr6c/cs6c (AC10) and Tenda trx2 uImage wrappers. " +
            "Read-only.";

        public NyaFsTendaPlugin() : base("image.tenda", "tenda")
        {
        }

        public override string DisplayName => "Tenda router firmware";
        public override string[] Aliases => new[] { "tenda-fw", "tenda-trx", "cr6c", "cs6c" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 109;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private TendaFirmwareImage CacheImage;

        private TendaFirmwareImage Parse(ImageData Image)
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

                TendaFirmwareImage Parsed = null;
                try
                {
                    if (Image.Length >= 0x50)
                        Parsed = TendaFirmwareImage.TryParse(Image);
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
                    (Part.Offset + Part.Size > Image.Length))
                    continue;

                byte[] Content = null;
                ImageData Window = null;
                if (Part.Size <= 64L * 1024 * 1024)
                    Content = Image.ReadArray(Part.Offset, Part.Size);
                else
                    Window = Image.Window(Part.Offset, Part.Size);

                Result.Add(new ContainedImage(Part.Name, Part.Kind, null,
                    Part.Offset, Part.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Part.Description, null,
                    false, false, (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("container", Firmware.Container);
            if (Firmware.LoadAddress != 0)
                yield return new KeyValuePair<string, string>("load-address", $"0x{Firmware.LoadAddress:x8}");
            if (Firmware.FlashOffset != 0)
                yield return new KeyValuePair<string, string>("flash-offset", $"0x{Firmware.FlashOffset:x}");
            if (Firmware.ImageLength != 0)
                yield return new KeyValuePair<string, string>("image-length", Firmware.ImageLength.ToString());
            if (Firmware.TrxLength != 0)
                yield return new KeyValuePair<string, string>("trx-length", Firmware.TrxLength.ToString());

            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    $"@0x{Part.Offset:x}+0x{Part.Size:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Names = new List<string>();
            foreach (var Part in Firmware.Partitions)
                Names.Add(Part.Name);
            return $"Tenda {Firmware.Container} firmware ({String.Join(", ", Names)})";
        }
    }
}
