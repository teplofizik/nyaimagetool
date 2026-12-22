using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsHufh
{
    /// <summary>
    /// Fullhan `HUFH` recovery ROM (the SD-card backup written by Fullhan-based
    /// IP cameras, e.g. `P05H_recovery.rom`). The header and the u32 CRC32 values
    /// are parsed, and every valid partition is exposed as a lazy child so the
    /// standard pipeline can detect uImage/SquashFS/JFFS2 inside.
    ///
    /// Read-only: the recovery ROM is created by the camera, and both the header
    /// and the trailing data CRC32 are reported but never regenerated.
    /// </summary>
    public class NyaFsHufhPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Fullhan `HUFH` recovery ROM (the SD-card backup written by Fullhan-based IP cameras, e.g. " +
            "`P05H_recovery.rom`). The header and the u32 CRC32 values are parsed, and every valid partition is " +
            "exposed as a lazy child so the standard pipeline can detect uImage/SquashFS/JFFS2 inside. Read-only: the " +
            "recovery ROM is created by the camera, and both the header and the trailing data CRC32 are reported but " +
            "never regenerated.";

        public NyaFsHufhPlugin() : base("image.hufh", "hufh")
        {
        }

        public override string DisplayName => "Fullhan HUFH recovery ROM";
        public override string[] Aliases => new[] { "hfuh", "fullhan", "fullhan-recovery" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        public override bool DetectImage(ImageData Image) => HufhImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = HufhImage.TryParse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Part in Firmware.Partitions)
            {
                if (!Part.Valid || (Part.Size == 0) || (Part.DataOffset < 0))
                    continue;

                var Name = (Part.Name.Length > 0) ? Part.Name : "part" + Part.Index;
                var Description = Part.MtdDevice;
                if (Part.FlashOffset != 0)
                    Description += " @0x" + Part.FlashOffset.ToString("x");

                // Filesystem readers take Data.Raw (the whole parent image), so a
                // window is not enough for the nested SquashFS/JFFS2 detection:
                // materialize the partition when it fits into an array.
                byte[] Content = null;
                try
                {
                    if (Part.Size <= Int32.MaxValue)
                        Content = Image.ReadArray(Part.DataOffset, Part.Size);
                }
                catch
                {
                    Content = null;
                }

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Part.DataOffset, Part.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false, (Content == null) ? Image.Window(Part.DataOffset, Part.Size, Name) : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = HufhImage.TryParse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", "0x" + Firmware.Version.ToString("x8"));
            yield return new KeyValuePair<string, string>("build-date", Firmware.BuildDate);
            yield return new KeyValuePair<string, string>("firmware-version", Firmware.FirmwareVersion.ToString());
            if (Firmware.ProductName.Length > 0)
                yield return new KeyValuePair<string, string>("product", Firmware.ProductName);
            if (Firmware.FlashType.Length > 0)
                yield return new KeyValuePair<string, string>("flash-type", Firmware.FlashType);
            yield return new KeyValuePair<string, string>("partitions", Firmware.Partitions.Length.ToString());
            yield return new KeyValuePair<string, string>("data-offset", "0x" + Firmware.DataOffset.ToString("x"));
            yield return new KeyValuePair<string, string>("header-crc",
                "0x" + Firmware.HeaderCrc.ToString("x8") +
                (Firmware.HeaderCrcValid ? " (valid)" : " (invalid)"));
            yield return new KeyValuePair<string, string>("data-crc",
                "0x" + Firmware.DataCrc.ToString("x8") +
                (Firmware.DataCrcValid ? " (valid)" : " (invalid)"));

            foreach (var Part in Firmware.Partitions)
            {
                var Details = Part.MtdDevice + " @0x" + Part.FlashOffset.ToString("x") +
                    " " + Part.Size + " bytes v" + Part.Version +
                    (Part.Valid ? "" : " invalid");
                yield return new KeyValuePair<string, string>(
                    Part.Name.Length > 0 ? Part.Name : "part" + Part.Index, Details);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = HufhImage.TryParse(Image);
            if (Firmware == null)
                return null;

            var Product = (Firmware.ProductName.Length > 0) ? Firmware.ProductName + " " : "";
            return "Fullhan HUFH recovery ROM (" + Product + Firmware.Partitions.Length +
                " partitions, " + Firmware.DataLength + " bytes of data)";
        }
    }
}
