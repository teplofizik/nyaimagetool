using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAnjoy
{
    /// <summary>
    /// Anjvision/Anjoy `ANJOY888` firmware. The uImage kernel and the SquashFS
    /// rootfs are exposed as lazy children, so the usual plugins detect them.
    /// Read-only.
    /// </summary>
    public sealed class NyaFsAnjoyPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Anjvision/Anjoy `ANJOY888` firmware. The uImage kernel and the SquashFS rootfs are exposed as lazy " +
            "children, so the usual plugins detect them. Read-only.";

        public NyaFsAnjoyPlugin() : base("image.anjoy", "anjoy")
        {
        }

        public override string DisplayName => "Anjvision/Anjoy firmware";
        public override string[] Aliases => new[] { "anjoy", "anjvision", "anjvision-firmware" };
        public override string[] Extensions => new[] { ".anjoy" };
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AnjoyImage CacheImage;

        private AnjoyImage Parse(ImageData Image)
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

                AnjoyImage Parsed = null;
                try
                {
                    if ((Image.Length >= AnjoyImage.OuterHeaderSize + 32) && (Image.Length <= AnjoyImage.MaxSize))
                        Parsed = AnjoyImage.TryParse(Image.ReadArray(0, Math.Min(Image.Length, 1024)), Image.Length);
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
                new ContainedImage("kernel", ImageKind.Unknown, null,
                    Firmware.KernelOffset, Firmware.KernelSize, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"Anjoy kernel ({Firmware.Model})", null,
                    false, false, Image.Window(Firmware.KernelOffset, Firmware.KernelSize, "")),
                new ContainedImage("rootfs", ImageKind.Unknown, null,
                    Firmware.RootfsOffset, Firmware.RootfsLength, null,
                    CompressionType.IH_COMP_NONE, null,
                    "Anjoy rootfs (SquashFS)", null,
                    false, false, Image.Window(Firmware.RootfsOffset, Firmware.RootfsLength, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("model", Firmware.Model);
            yield return new KeyValuePair<string, string>("checksum", $"0x{Firmware.Checksum:x8}");
            yield return new KeyValuePair<string, string>("kernel", $"offset=0x{Firmware.KernelOffset:x} size={Firmware.KernelSize}");
            yield return new KeyValuePair<string, string>("kernel.crc32", $"0x{Firmware.KernelCrc:x8}");
            yield return new KeyValuePair<string, string>("rootfs", $"offset=0x{Firmware.RootfsOffset:x} size={Firmware.RootfsLength}");

            if (Image.CanMaterialize && (Image.Length <= (64L << 20)))
            {
                var Data = Image.Materialize();
                var Actual = AnjoyImage.Crc32(Data, Firmware.KernelOffset, Firmware.KernelSize);
                yield return new KeyValuePair<string, string>("kernel.crc32.valid",
                    (Actual == Firmware.KernelCrc) ? "yes" : $"no (0x{Actual:x8})");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Anjvision firmware v{Firmware.Version} ({Firmware.Model})";
        }
    }
}
