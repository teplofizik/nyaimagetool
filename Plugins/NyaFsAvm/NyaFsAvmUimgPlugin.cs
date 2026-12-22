using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAvm
{
    /// <summary>
    /// AVM uimg firmware container ("VER3", used by FRITZ!Box firmware
    /// update files, e.g. 6591/6660 Cable). Exposes its partitions as lazy
    /// children. Read-only.
    /// </summary>
    public sealed class NyaFsAvmUimgPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "AVM uimg firmware container (\"VER3\", used by FRITZ!Box firmware update files, e.g. 6591/6660 Cable)." +
            "Exposes its partitions as lazy children. Read-only.";

        public NyaFsAvmUimgPlugin() : base("image.avm-uimg", "avm-uimg")
        {
        }

        public override string DisplayName => "AVM uimg firmware";
        public override string[] Aliases => new[] { "avm-uimg", "avm", "uimg", "fritz-uimg", "fritzbox-uimg" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AvmUimgImage CacheImage;

        private AvmUimgImage Parse(ImageData Image)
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

                AvmUimgImage Parsed = null;
                try
                {
                    if (Image.Length > AvmUimgImage.HeaderSize)
                        Parsed = AvmUimgImage.TryParse(Image);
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

                var Window = Image.Window(Part.Offset, Part.Size);
                Result.Add(new ContainedImage(Part.Name, ImageKind.Unknown, null,
                    Part.Offset, Part.Size, null,
                    CompressionType.IH_COMP_NONE, null, Part.Description, null,
                    false, false, Window));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            if (!String.IsNullOrEmpty(Firmware.Name))
                yield return new KeyValuePair<string, string>("name", Firmware.Name);
            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("size", Firmware.Size.ToString());
            yield return new KeyValuePair<string, string>("created", Firmware.CreatedUtc.ToString("yyyy-MM-dd HH:mm:ss") + " UTC");
            yield return new KeyValuePair<string, string>("partitions", Firmware.PartitionCount.ToString());
            yield return new KeyValuePair<string, string>("header-crc", Firmware.HeaderCrcValid ? "ok" : "mismatch");
            yield return new KeyValuePair<string, string>("data-crc", Firmware.DataCrcValid ? "ok" : "mismatch");

            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>(Part.Name,
                    $"dev={Part.Device} @0x{Part.Offset:x}+0x{Part.Size:x} crc=0x{Part.Crc:x8}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"AVM uimg \"{Firmware.Name}\" v{Firmware.Version} " +
                $"({Firmware.PartitionCount} partitions, {Firmware.Size} bytes)";
        }
    }
}
