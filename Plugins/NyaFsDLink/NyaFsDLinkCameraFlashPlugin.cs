using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link DCS-93x / Trendnet TV-IP55x/65x SPI flash firmware: U-Boot uImage
    /// + LZMA kernel uImage + LZMA-compressed newc CPIO rootfs appended inside
    /// the decompressed kernel. Read-only; exposes `bootloader`, `kernel` (raw
    /// uImages) and `rootfs` (CPIO archive).
    /// </summary>
    public sealed class NyaFsDLinkCameraFlashPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link DCS-93x / Trendnet TV-IP55x/65x SPI flash firmware: U-Boot uImage + LZMA kernel uImage + " +
            "LZMA-compressed newc CPIO rootfs appended inside the decompressed kernel. Read-only; exposes " +
            "`bootloader`, `kernel` (raw uImages) and `rootfs` (CPIO archive).";

        public NyaFsDLinkCameraFlashPlugin() : base("image.dlink-camera-flash", "dlink-camera-flash")
        {
        }

        public override string DisplayName => "D-Link/Trendnet DCS-93x SPI flash firmware";
        public override string[] Aliases => new[]
        {
            "dlink-camera-flash", "dcs93x", "spi-flash-image", "dlink-spiflash"
        };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkCameraFlashImage CacheImage;

        private DLinkCameraFlashImage Parse(ImageData Image)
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

                DLinkCameraFlashImage Parsed = null;
                try
                {
                    Parsed = DLinkCameraFlashImage.TryParse(Image.ReadArray(0, Image.Length));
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
            var KernelAdded = false;
            foreach (var Part in Firmware.Partitions)
            {
                var Name = (Part == Firmware.Bootloader) ? "bootloader" :
                    ((Part == Firmware.Kernel) ? "kernel" : "partition_" + Part.Offset.ToString("x"));
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null, Part.Offset,
                    Part.TotalSize, Part.Content, CompressionType.IH_COMP_NONE, null,
                    $"uImage '{Part.Name}' (type {Part.Type}, compression {Part.Compression})"));
                if ((Part == Firmware.Kernel) && !KernelAdded)
                {
                    Result.Add(new ContainedImage("rootfs", ImageKind.Unknown, null, 0,
                        Firmware.Rootfs.Length, Firmware.Rootfs, CompressionType.IH_COMP_NONE, null,
                        "LZMA CPIO rootfs embedded in the decompressed kernel"));
                    KernelAdded = true;
                }
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("layout", Firmware.Layout);
            yield return new KeyValuePair<string, string>("bootloader", Firmware.Bootloader.Name);
            yield return new KeyValuePair<string, string>("bootloader-size", Firmware.Bootloader.Size.ToString());
            yield return new KeyValuePair<string, string>("kernel", Firmware.Kernel.Name);
            yield return new KeyValuePair<string, string>("kernel-offset", $"0x{Firmware.Kernel.Offset:x}");
            yield return new KeyValuePair<string, string>("kernel-compression", "LZMA");
            yield return new KeyValuePair<string, string>("rootfs-size", Firmware.Rootfs.Length.ToString());
            yield return new KeyValuePair<string, string>("partitions", Firmware.Partitions.Length.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"D-Link/Trendnet SPI flash image ({Firmware.Layout}, {Firmware.Partitions.Length} parts, " +
                $"kernel @0x{Firmware.Kernel.Offset:x}, CPIO rootfs {Firmware.Rootfs.Length} bytes)";
        }
    }
}
