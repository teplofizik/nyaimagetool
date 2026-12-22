using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAmbarella
{
    /// <summary>
    /// Ambarella FwMod/AmbaSysFW firmware reader (H22 action cameras/dashcams).
    /// Exposes each section as a lazy child `sectionN.bin`; nested ROMFS,
    /// SquashFS, DTB, uImage/ELF payloads are detected by the normal pipeline.
    /// </summary>
    public sealed class NyaFsAmbarellaPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Ambarella FwMod/AmbaSysFW firmware reader (H22 action cameras/dashcams). Exposes each section as a lazy " +
            "child `sectionN.bin`; nested ROMFS, SquashFS, DTB, uImage/ELF payloads are detected by the normal " +
            "pipeline.";

        public NyaFsAmbarellaPlugin() : base("image.ambarella-fw", "ambarella-fw")
        {
        }

        public override string DisplayName => "Ambarella FwMod firmware";
        public override string[] Aliases => new[] { "ambarella", "ambarella-fw", "amba-fw", "fwmod", "ambarella-fwmod" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 115;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AmbaFirmwareImage CacheImage;

        private AmbaFirmwareImage Parse(ImageData Image)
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

                AmbaFirmwareImage Parsed = null;
                try
                {
                    Parsed = AmbaFirmwareImage.TryParse(Image);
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
            foreach (var Sec in Firmware.Sections)
            {
                var Name = $"section{Sec.Index}.bin";
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Sec.PayloadOffset, Sec.Size, null,
                    CompressionType.IH_COMP_NONE, null,
                    $"Ambarella section {Sec.Index} ({Sec.Kind}, {Sec.Size} bytes, load 0x{Sec.LoadAddress:x8})",
                    null, false, false,
                    Image.Window(Sec.PayloadOffset, Sec.Size, "")));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("format", "ambarella-fw");
            yield return new KeyValuePair<string, string>("header-size", $"0x{Firmware.HeaderSize:x}");
            yield return new KeyValuePair<string, string>("file-crc", $"0x{Firmware.FileCrcStored:x8}");
            yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());
            foreach (var Sec in Firmware.Sections)
                yield return new KeyValuePair<string, string>("section" + Sec.Index,
                    $"offset=0x{Sec.Offset:x} payload=0x{Sec.PayloadOffset:x} size=0x{Sec.Size:x} load=0x{Sec.LoadAddress:x8} version=0x{Sec.Version:x8} kind={Sec.Kind}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"Ambarella firmware ({Firmware.Sections.Length} sections, header 0x{Firmware.HeaderSize:x}, file CRC 0x{Firmware.FileCrcStored:x8})";
        }
    }
}
