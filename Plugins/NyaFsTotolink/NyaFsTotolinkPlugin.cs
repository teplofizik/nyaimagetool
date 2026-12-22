using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsTotolink
{
    /// <summary>
    /// Totolink `.web` router firmware (USERDATABIN / COMPDS wrapper with a
    /// Realtek cr6c/cs6c kernel and SquashFS rootfs). Read-only.
    /// </summary>
    public sealed class NyaFsTotolinkPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Totolink `.web` router firmware (USERDATABIN / COMPDS wrapper with a Realtek cr6c/cs6c kernel and " +
            "SquashFS rootfs). Read-only.";

        public NyaFsTotolinkPlugin() : base("image.totolink", "totolink")
        {
        }

        public override string DisplayName => "Totolink router firmware";
        public override string[] Aliases => new[] { "totolink-web", "userdatabin", "compds" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 109;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private TotolinkFirmwareImage CacheImage;

        private TotolinkFirmwareImage Parse(ImageData Image)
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

                TotolinkFirmwareImage Parsed = null;
                try
                {
                    if (Image.Length >= 0x100)
                        Parsed = TotolinkFirmwareImage.TryParse(Image);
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

            yield return new KeyValuePair<string, string>("container", Firmware.Variant);
            if (!String.IsNullOrEmpty(Firmware.Product))
                yield return new KeyValuePair<string, string>("product", Firmware.Product);
            if (!String.IsNullOrEmpty(Firmware.Md5))
                yield return new KeyValuePair<string, string>("md5", Firmware.Md5);
            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    $"@0x{Part.Offset:x}+0x{Part.Size:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Product = String.IsNullOrEmpty(Firmware.Product) ? "" : " " + Firmware.Product;
            return $"Totolink {Firmware.Variant} firmware{Product} " +
                $"({Firmware.Partitions.Length} parts, rootfs @0x{Firmware.Partitions[1].Offset:x})";
        }
    }
}
