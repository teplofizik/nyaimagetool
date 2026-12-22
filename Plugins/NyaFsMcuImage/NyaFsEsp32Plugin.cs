using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsMcuImage
{
    /// <summary>
    /// ESP32 firmware image reader (magic 0xE9). Exposes code/data segments as
    /// children and finds a 4 KiB-aligned nested app image in merged flash
    /// dumps (for example bootloader + partition table + app).
    /// </summary>
    public sealed class NyaFsEsp32Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "ESP32 firmware image reader (magic 0xE9). Exposes code/data segments as children and finds a 4 " +
            "KiB-aligned nested app image in merged flash dumps (for example bootloader + partition table + app).";

        public NyaFsEsp32Plugin() : base("image.esp32", "esp32")
        {
        }

        public override string DisplayName => "ESP32 firmware image";
        public override string[] Aliases => new[] { "esp32", "espressif", "esp32-image", "esp-idf" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private Esp32Image CacheImage;

        private Esp32Image Parse(ImageData Image)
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

                Esp32Image Parsed = null;
                try
                {
                    Parsed = Esp32Image.TryParse(Image);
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
            foreach (var Seg in Firmware.Segments)
            {
                Result.Add(new ContainedImage(
                    $"segment{Seg.Index}_0x{Seg.LoadAddress:x8}.bin",
                    ImageKind.Unknown, null, Seg.Offset, Seg.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"ESP32 segment {Seg.Index} load=0x{Seg.LoadAddress:x8} ({Seg.Size} bytes)",
                    null, false, false, Image.Window(Seg.Offset, Seg.Size, "")));
            }

            var Next = Esp32Image.FindNext(Image, Firmware.ImageEnd);
            if (Next != null)
            {
                long Length = Next.ImageEnd - Next.ImageOffset;
                Result.Add(new ContainedImage(
                    $"image@0x{Next.ImageOffset:x}",
                    ImageKind.Unknown, null, Next.ImageOffset, Length, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"Merged ESP32 image at 0x{Next.ImageOffset:x} ({Length} bytes)",
                    null, false, false, Image.Window(Next.ImageOffset, Length, "")));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("layout", "esp32-image");
            yield return new KeyValuePair<string, string>("segments", Firmware.Segments.Length.ToString());
            yield return new KeyValuePair<string, string>("entry", $"0x{Firmware.EntryAddress:x8}");
            yield return new KeyValuePair<string, string>("chip-id", Firmware.ChipId.ToString());
            yield return new KeyValuePair<string, string>("spi", $"mode={Firmware.SpiMode} size={Firmware.SpiSize} freq={Firmware.SpiFreq}");
            yield return new KeyValuePair<string, string>("checksum", $"0x{Firmware.Checksum:x2}");
            if (Firmware.HashAppended)
                yield return new KeyValuePair<string, string>("sha256", Convert.ToHexString(Firmware.Sha256).ToLowerInvariant());
            for (var I = 0; I < Firmware.Segments.Length; I++)
            {
                var Seg = Firmware.Segments[I];
                yield return new KeyValuePair<string, string>("segment" + I,
                    $"load=0x{Seg.LoadAddress:x8} offset=0x{Seg.Offset:x} size={Seg.Size}");
            }
            var Next = Esp32Image.FindNext(Image, Firmware.ImageEnd);
            if (Next != null)
                yield return new KeyValuePair<string, string>("merged-image", $"offset=0x{Next.ImageOffset:x} size={Next.ImageEnd - Next.ImageOffset}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"ESP32 firmware image ({Firmware.Segments.Length} segments, entry 0x{Firmware.EntryAddress:x8}" +
                (Firmware.HashAppended ? ", SHA-256" : "") + ")";
        }
    }
}
