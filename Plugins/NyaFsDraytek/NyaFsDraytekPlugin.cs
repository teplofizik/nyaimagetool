using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDraytek
{
    /// <summary>
    /// DrayTek DrayBoot firmware container (Vigor 2860/2862 and relatives).
    /// Read-only.
    /// </summary>
    public sealed class NyaFsDraytekPlugin : CompositeImagePlugin
    {
        public override string Description => "DrayTek DrayBoot firmware container (Vigor 2860/2862 and relatives). Read-only.";

        public NyaFsDraytekPlugin() : base("image.draytek-drayboot", "draytek-drayboot")
        {
        }

        public override string DisplayName => "DrayTek DrayBoot firmware";
        public override string[] Aliases => new[] { "draytek", "drayboot", "draytek-fw", "vigor" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 108;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DraytekDraybootImage CacheImage;

        private DraytekDraybootImage Parse(ImageData Image)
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

                DraytekDraybootImage Parsed = null;
                try
                {
                    if ((Image.Length >= DraytekDraybootImage.HeaderSize + 4) &&
                        (Image.Length <= DraytekDraybootImage.MaxImageSize))
                        Parsed = DraytekDraybootImage.TryParse(Image);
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
                    (Part.Offset + Part.Size > Firmware.Payload.Length))
                    continue;

                byte[] Content = null;
                ImageData Window = null;
                if (Part.Size <= 64L * 1024 * 1024)
                {
                    Content = new byte[Part.Size];
                    Buffer.BlockCopy(Firmware.Payload, (int)Part.Offset, Content, 0, (int)Part.Size);
                }
                else
                {
                    Window = Image.Window(DraytekDraybootImage.HeaderSize + Part.Offset, Part.Size, Part.Name);
                }

                Result.Add(new ContainedImage(Part.Name, Part.Kind, null,
                    DraytekDraybootImage.HeaderSize + Part.Offset, Part.Size, Content,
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

            yield return new KeyValuePair<string, string>("image-size", Firmware.ImageSize.ToString());
            yield return new KeyValuePair<string, string>("checksum", Firmware.ChecksumValid ? "ok" : "mismatch");
            yield return new KeyValuePair<string, string>("payload", Firmware.Payload.Length.ToString());
            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    $"@0x{Part.Offset:x} {Part.Size} bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"DrayTek DrayBoot firmware ({Firmware.Payload.Length} bytes payload, " +
                $"{Firmware.Partitions.Length} parts)";
        }
    }
}
