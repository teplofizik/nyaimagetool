using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsInstar
{
    /// <summary>
    /// INSTAR BNEG firmware: a tiny header followed by `kernel` and `rootfs`.
    /// Both are exposed as lazy children so the usual kernel/filesystem plugins
    /// detect them (ROMFS rootfs in the known IN-2905 v2 image). Read-only.
    /// </summary>
    public sealed class NyaFsBnegPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "INSTAR BNEG firmware: a tiny header followed by `kernel` and `rootfs`. Both are exposed as lazy children " +
            "so the usual kernel/filesystem plugins detect them (ROMFS rootfs in the known IN-2905 v2 image). " +
            "Read-only.";

        public NyaFsBnegPlugin() : base("image.bneg", "bneg")
        {
        }

        public override string DisplayName => "INSTAR BNEG firmware";
        public override string[] Aliases => new[] { "bneg", "instar", "instar-bneg" };
        public override string[] Extensions => new[] { ".bneg" };
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BnegImage CacheImage;

        private BnegImage Parse(ImageData Image)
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

                BnegImage Parsed = null;
                try
                {
                    if ((Image.Length >= BnegImage.HeaderSize) && (Image.Length <= BnegImage.MaxSize))
                        Parsed = BnegImage.TryParse(Image.ReadArray(0, BnegImage.HeaderSize), Image.Length);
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
                Section(Image, "kernel", Firmware.KernelOffset, Firmware.KernelLength,
                    "BNEG kernel (ZIP with linux.bin)"),
                Section(Image, "rootfs", Firmware.RootfsOffset, Firmware.RootfsLength,
                    "BNEG rootfs (ROMFS)")
            };
        }

        private static ContainedImage Section(ImageData Image, string Name, long Offset, long Length, string Description) =>
            new ContainedImage(Name, ImageKind.Unknown, null, Offset, Length, null,
                CompressionType.IH_COMP_NONE, null, Description, null,
                false, false, Image.Window(Offset, Length, ""));

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", $"{Firmware.Major}.{Firmware.Minor}");
            yield return new KeyValuePair<string, string>("kernel", $"offset=0x{Firmware.KernelOffset:x} size={Firmware.KernelLength}");
            yield return new KeyValuePair<string, string>("rootfs", $"offset=0x{Firmware.RootfsOffset:x} size={Firmware.RootfsLength}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"INSTAR BNEG firmware v{Firmware.Major}.{Firmware.Minor}";
        }
    }
}
