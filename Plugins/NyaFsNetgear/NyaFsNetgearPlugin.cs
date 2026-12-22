using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;

namespace NyaFsNetgear
{
    /// <summary>
    /// Netgear router firmware reader: CHK (`*#$^`) and text-header IMG.
    /// Read-only: CHK checksums and image signatures are not regenerated.
    /// </summary>
    public class NyaFsNetgearPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Netgear router firmware reader: CHK (`*#$^`) and text-header IMG. Read-only: CHK checksums and image " +
            "signatures are not regenerated.";

        public NyaFsNetgearPlugin() : base("image.netgear", "netgear")
        {
        }

        public override string DisplayName => "Netgear router firmware";
        public override string[] Aliases => new[] { "chk", "netgear-chk" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 105;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private long CacheOffset;
        private long CacheLength;
        private NetgearFirmware CacheFirmware;

        private NetgearFirmware Parse(ImageData Image)
        {
            if ((Image == null) || (Image.Raw == null))
                return null;

            lock (CacheLock)
            {
                if (ReferenceEquals(CacheRaw, Image.Raw) &&
                    (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    return CacheFirmware;

                var Parsed = NetgearFirmware.TryParse(Image.ReadArray(0, Image.Length));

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

            if (Firmware.HasKernel)
                Add(Result, Firmware.Raw, "kernel", Firmware.KernelOffset, Firmware.KernelSize,
                    Firmware.Variant == NetgearVariant.Img ? ImageKind.Kernel : ImageKind.Unknown);

            if (Firmware.HasRootFs)
                Add(Result, Firmware.Raw, "rootfs", Firmware.RootFsOffset, Firmware.RootFsSize, ImageKind.Unknown);
            else if ((Firmware.HeaderSize > 0) && (Firmware.HeaderSize < Firmware.Raw.Length))
                Add(Result, Firmware.Raw, "payload", Firmware.HeaderSize, Firmware.Raw.Length - Firmware.HeaderSize, ImageKind.Unknown);

            return Result.ToArray();
        }

        private static void Add(List<ContainedImage> Result, byte[] Raw, string Name, int Offset, int Size, ImageKind Kind)
        {
            if ((Offset < 0) || (Size <= 0) || ((long)Offset + Size > Raw.Length))
                return;

            var Data = new byte[Size];
            Buffer.BlockCopy(Raw, Offset, Data, 0, Size);
            Result.Add(new ContainedImage(Name, Kind, null, Offset, Size, Data));
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("variant",
                Firmware.Variant == NetgearVariant.Chk ? "chk" : "img");
            if (!String.IsNullOrEmpty(Firmware.BoardId))
                yield return new KeyValuePair<string, string>("board", Firmware.BoardId);
            if (!String.IsNullOrEmpty(Firmware.Device))
                yield return new KeyValuePair<string, string>("device", Firmware.Device);
            if (!String.IsNullOrEmpty(Firmware.Version))
                yield return new KeyValuePair<string, string>("version", Firmware.Version);
            if (!String.IsNullOrEmpty(Firmware.Region))
                yield return new KeyValuePair<string, string>("region", Firmware.Region);

            if (Firmware.Variant == NetgearVariant.Chk)
            {
                yield return new KeyValuePair<string, string>("kernel",
                    $"0x{Firmware.KernelOffset:x}+0x{Firmware.KernelSize:x}");
                yield return new KeyValuePair<string, string>("kernel-crc", $"0x{Firmware.KernelChecksum:x8}");
                yield return new KeyValuePair<string, string>("rootfs-crc", $"0x{Firmware.RootFsChecksum:x8}");
                yield return new KeyValuePair<string, string>("image-crc", $"0x{Firmware.ImageChecksum:x8}");
                yield return new KeyValuePair<string, string>("header-crc", $"0x{Firmware.HeaderChecksum:x8}");
            }

            if (Firmware.HasRootFs)
                yield return new KeyValuePair<string, string>("rootfs",
                    $"0x{Firmware.RootFsOffset:x}+0x{Firmware.RootFsSize:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            if (Firmware.Variant == NetgearVariant.Chk)
                return $"Netgear CHK {Firmware.BoardId}, rootfs @0x{Firmware.RootFsOffset:x}";

            return $"Netgear IMG {Firmware.Device} {Firmware.Version} ({Firmware.Region}), rootfs @0x{Firmware.RootFsOffset:x}";
        }
    }
}
