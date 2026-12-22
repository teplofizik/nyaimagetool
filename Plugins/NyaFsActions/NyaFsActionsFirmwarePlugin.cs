using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsActions
{
    /// <summary>
    /// Actions Semiconductor EZTool firmware package (`ActionsFirmware`,
    /// e.g. Micca photo frame `AMAMUPUP.bin`). Exposes its named sections as
    /// lazy children; the `FIRM` section is an LFI image detected by
    /// <see cref="NyaFsActionsLfiPlugin"/>.
    /// </summary>
    public sealed class NyaFsActionsFirmwarePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Actions Semiconductor EZTool firmware package (`ActionsFirmware`, e.g. Micca photo frame `AMAMUPUP.bin`). " +
            "Exposes its named sections as lazy children; the `FIRM` section is an LFI image detected by " +
            "NyaFsActionsLfiPlugin.";

        public NyaFsActionsFirmwarePlugin() : base("image.actions-firmware", "actions-firmware")
        {
        }

        public override string DisplayName => "Actions EZTool firmware package";
        public override string[] Aliases => new[] { "actions-firmware", "actions-eztool", "eztool" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private ActionsFirmwareImage CacheImage;

        private ActionsFirmwareImage Parse(ImageData Image)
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

                ActionsFirmwareImage Parsed = null;
                try
                {
                    Parsed = ActionsFirmwareImage.TryParse(Image);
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
            var Used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Sec in Firmware.Sections)
            {
                var Name = UniqueName(Sec.Name + ".bin", Used);
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Sec.Offset, Sec.Size, null, CompressionType.IH_COMP_NONE, null,
                    Sec.Description, null, false, false,
                    Image.Window(Sec.Offset, Sec.Size, "")));
            }
            return Result.ToArray();
        }

        private static string UniqueName(string Name, HashSet<string> Used)
        {
            var Result = Name;
            var Suffix = 2;
            while (!Used.Add(Result))
            {
                var Dot = Result.LastIndexOf('.');
                Result = (Dot > 0)
                    ? Result.Substring(0, Dot) + "_" + Suffix + Result.Substring(Dot)
                    : Result + "_" + Suffix;
                Suffix++;
            }
            return Result;
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("ez-tool", Firmware.EzToolVersion);
            yield return new KeyValuePair<string, string>("sections", Firmware.Sections.Length.ToString());
            yield return new KeyValuePair<string, string>("checksum", $"0x{Firmware.StoredChecksum:x8}");
            foreach (var Sec in Firmware.Sections)
                yield return new KeyValuePair<string, string>("section" + Sec.Index,
                    $"name={Sec.Name} offset=0x{Sec.Offset:x} size=0x{Sec.Size:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            string FirmVar = "";
            foreach (var Sec in Firmware.Sections)
                if (Sec.Name == "FIRM")
                {
                    FirmVar = $", FIRM {Sec.Size} bytes";
                    break;
                }

            return $"Actions EZTool firmware ({Firmware.EzToolVersion}, {Firmware.Sections.Length} sections{FirmVar})";
        }
    }
}
