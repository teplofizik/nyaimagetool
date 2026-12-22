using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsVxWorks
{
    /// <summary>
    /// TP-Link VxWorks firmware (zlib-compressed application + MemFS resources).
    /// Read-only.
    /// </summary>
    public class NyaFsVxWorksFirmwarePlugin : CompositeImagePlugin
    {
        public override string Description => "TP-Link VxWorks firmware (zlib-compressed application + MemFS resources). Read-only.";

        public NyaFsVxWorksFirmwarePlugin() : base("image.tplink-vxworks", "tplink-vxworks")
        {
        }

        public override string DisplayName => "TP-Link VxWorks firmware";
        public override string[] Aliases => new[] { "vxworks", "vxworks-fw", "tplink-vxworks-fw" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private VxWorksFirmware CacheImage;

        private VxWorksFirmware Parse(ImageData Image)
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

                var Parsed = VxWorksFirmware.TryParse(Image);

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

            var Boot = Image.ReadArray(0, Firmware.ZlibOffset);
            Result.Add(new ContainedImage("boot", ImageKind.Unknown, null,
                0, Boot.Length, Boot, CompressionType.IH_COMP_NONE, null, "vendor header", null,
                false, false));

            Result.Add(new ContainedImage("application", ImageKind.Unknown, null,
                -1, Firmware.Application.Length, Firmware.Application,
                CompressionType.IH_COMP_NONE, null, "decompressed zlib application", null,
                false, false));

            var MemFsSize = Firmware.MemFs.TotalSize;
            var MemFs = new byte[MemFsSize];
            Buffer.BlockCopy(Firmware.Application, (int)Firmware.MemFsOffset, MemFs, 0, (int)MemFsSize);
            Result.Add(new ContainedImage("memfs", ImageKind.Unknown, null,
                -1, MemFs.Length, MemFs, CompressionType.IH_COMP_NONE, null,
                "MemFS (" + Firmware.MemFs.Files.Length + " files)", null, false, false));

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("size-field", Firmware.SizeField.ToString());
            yield return new KeyValuePair<string, string>("header-size", Firmware.HeaderSize.ToString());
            yield return new KeyValuePair<string, string>("zlib-offset", "0x" + Firmware.ZlibOffset.ToString("x"));
            yield return new KeyValuePair<string, string>("application-size", Firmware.Application.Length.ToString());
            yield return new KeyValuePair<string, string>("memfs-offset", "0x" + Firmware.MemFsOffset.ToString("x"));
            yield return new KeyValuePair<string, string>("memfs-version", Firmware.MemFs.Version.ToString());
            yield return new KeyValuePair<string, string>("memfs-files", Firmware.MemFs.Files.Length.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "TP-Link VxWorks firmware (zlib + MemFS, " +
                Firmware.MemFs.Files.Length + " files)";
        }
    }
}
